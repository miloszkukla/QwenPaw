using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace QwenPaw.Hub;

/// <summary>A trusted host owns one Hub and the lifetime of its loopback listener.</summary>
public sealed partial class PawHub : IAsyncDisposable
{
    private readonly HubDatabase _db;
    private readonly HttpClient _client;
    private readonly FixedWindowRateLimiter _attempts = new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = 30,
        Window = TimeSpan.FromMinutes(1),
        AutoReplenishment = false
    });
    private bool _disposed;

    public HubAccounts Accounts { get; }
    public HubBudgets Budgets { get; }
    public HubProfiles Profiles { get; }

    public PawHub(string root, HubLauncher launch, int capacity = 20, TimeProvider? clock = null)
        : this(root, launch, capacity, clock, null) { }

    internal PawHub(string root, HubLauncher launch, int capacity, TimeProvider? clock, HttpMessageHandler? transport)
    {
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        _db = new(root, clock);
        try
        {
            Accounts = new(_db);
            Budgets = new(_db);
            Profiles = new(_db, Accounts, Budgets, launch, capacity);
            _client = new HttpClient(transport ?? new SocketsHttpHandler
            {
                UseCookies = false,
                UseProxy = false,
                AllowAutoRedirect = false,
                ActivityHeadersPropagator = null,
                ConnectTimeout = TimeSpan.FromSeconds(5),
                // A later generation may reuse an old port. Never reuse its pooled connection.
                PooledConnectionLifetime = TimeSpan.Zero
            }) { Timeout = Timeout.InfiniteTimeSpan };
        }
        catch
        {
            _db.Dispose();
            throw;
        }
    }

    public WebApplication Build(int port = 8000)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(PawHub).Assembly.GetName().Name
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = MaxBody;
            options.Limits.MaxConcurrentConnections = 128;
        });
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            var json = options.SerializerOptions;
            json.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            json.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            json.RespectNullableAnnotations = true;
            json.RespectRequiredConstructorParameters = true;
            json.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
        });

        var app = builder.Build();
        app.UseRouting();
        app.Use(Authorize);
        MapRoutes(app);
        return app;
    }

    private enum Gate { Public, Credentials, Session, Member, Admin, Proxy }

    private static void CheckLocal(HttpContext context)
    {
        var request = context.Request;
        var host = request.Host;
        if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address) ||
            !host.HasValue || !(host.Host == "127.0.0.1" || host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) ||
            (host.Port ?? 80) != context.Connection.LocalPort ||
            (request.Headers.TryGetValue("Origin", out var origin) &&
                (origin.Count != 1 || !string.Equals(origin[0], $"http://{host}", StringComparison.OrdinalIgnoreCase))) ||
            (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) &&
                (site.Count != 1 || site[0] is not ("same-origin" or "none"))))
            throw new HubException(403, "local_client_required");
    }

    private static string Token(HttpContext context)
    {
        var value = context.Request.Headers.Authorization;
        if (value.Count != 1 || !AuthenticationHeaderValue.TryParse(value[0], out var header) ||
            !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) || header.Parameter is not { Length: > 0 } token)
            throw new HubException(401, "session_required");
        return token;
    }

    private static HubAccountLease Session(HttpContext context)
    {
        var session = (HubAccountLease)context.Items[typeof(HubAccountLease)]!;
        if (session.Revoked.IsCancellationRequested)
            throw new HubException(401, "session_expired");
        return session;
    }

    private HubAccountLease AuthorizeSession(HttpContext context, Gate gate)
    {
        var token = Token(context);
        try { return Accounts.Require(token, gate == Gate.Proxy ? HubScope.Api : HubScope.Control); }
        catch (HubException error) when (error.Status == 403 && gate == Gate.Session)
        {
            return Accounts.Require(token, HubScope.Api);
        }
    }

    private async Task Authorize(HttpContext context, RequestDelegate next)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        try
        {
            CheckLocal(context);
            if (context.GetEndpoint()?.Metadata.GetMetadata<Access>() is not { } access)
                throw new HubException(404, "unknown_operation");
            if (access.Gate == Gate.Proxy)
                ValidateProxyRequest(context.Request);
            else
                LimitControlBody(context);

            if (access.Gate == Gate.Credentials)
            {
                _attempts.TryReplenish();
                using var attempt = _attempts.AttemptAcquire();
                if (!attempt.IsAcquired)
                    throw new HubException(429, "too_many_attempts");
            }

            using var session = access.Gate is Gate.Public or Gate.Credentials
                ? null : AuthorizeSession(context, access.Gate);
            if (access.Gate == Gate.Admin && session?.User.IsAdmin != true)
                throw new HubException(403, "admin_required");
            if (session != null)
                context.Items[typeof(HubAccountLease)] = session;
            await next(context);
        }
        catch (Exception ex)
        {
            if (response.HasStarted || context.RequestAborted.IsCancellationRequested)
            {
                context.Abort();
                return;
            }
            var (status, code) = ex switch
            {
                HubException error => (error.Status, error.Code),
                BadHttpRequestException bad => (bad.StatusCode, "invalid_request"),
                ArgumentException or JsonException or FormatException => (400, "invalid_request"),
                OperationCanceledException => (503, "operation_cancelled"),
                HttpRequestException or IOException => (502, "runtime_unavailable"),
                SqliteException => (503, "storage_unavailable"),
                _ => (500, "hub_failure")
            };
            response.Headers.Remove("Content-Disposition");
            response.StatusCode = status;
            if (status == 401) response.Headers.WWWAuthenticate = "Bearer";
            await response.WriteAsJsonAsync(new { detail = code }, context.RequestAborted);
        }
    }

    private sealed record Access(Gate Gate);

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        // A runtime that failed to stop still owns its profile. Keep the database locked for a retry.
        await Profiles.DisposeAsync();
        _disposed = true;
        _client.Dispose();
        _attempts.Dispose();
        _db.Dispose();
    }
}
