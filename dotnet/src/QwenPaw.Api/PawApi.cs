using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Api;

/// <summary>A single-profile administrative API. Callers own the store and runtime lifetime.</summary>
public sealed partial class PawApi
{
    private readonly PawStore _store;
    private readonly PawRuntime _runtime;
    private readonly Func<string, WorkspaceService> _workspace;
    private readonly byte[] _token;
    private Func<string, string, Attachment[]?, LiveRun>? StartTurn { get; init; }
    private Func<string, Task>? DeleteChat { get; init; }
    private Func<string, bool, Task<ChatSpec>>? ArchiveChat { get; init; }
    private Func<string, Task>? DeleteAgent { get; init; }
    private readonly Stopwatch _uptime = Stopwatch.StartNew();

    private PawApi(PawStore store, PawRuntime runtime, Func<string, WorkspaceService> workspace, string token)
    {
        _store = store;
        _runtime = runtime;
        _workspace = workspace;
        _token = Encoding.ASCII.GetBytes(token);
    }

    private static void ConfigureJson(JsonSerializerOptions options)
    {
        options.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false));
    }

    public static WebApplication Build(PawStore store, PawRuntime runtime, Func<string, WorkspaceService> workspace,
        string token, int port = 8088, QwenPaw.Inbox.BackgroundTasks? tasks = null,
        Func<string, string, Attachment[]?, LiveRun>? startTurn = null,
        Func<string, Task>? deleteChat = null, Func<string, Task>? deleteAgent = null,
        Func<string, bool, Task<ChatSpec>>? archiveChat = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(workspace);
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        if (token.Length > 4096 || token.Any(c => c is < '!' or > '~'))
            throw new ArgumentException("Use a printable ASCII bearer token without spaces.", nameof(token));
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);

        // Do not load an application's appsettings, URL bindings, forwarding middleware or
        // development exception pages from the working directory or ASPNETCORE_* variables.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(PawApi).Assembly.GetName().Name
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, port);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 28 * 1024 * 1024;
            options.Limits.MaxConcurrentConnections = 128;
        });
        builder.Logging.ClearProviders();
        builder.Services.AddRouting();
        builder.Services.ConfigureHttpJsonOptions(o => ConfigureJson(o.SerializerOptions));

        var app = builder.Build();
        var api = new PawApi(store, runtime, workspace, token)
        {
            Tasks = tasks, StartTurn = startTurn, DeleteChat = deleteChat, DeleteAgent = deleteAgent, ArchiveChat = archiveChat
        };
        app.Use(api.Authorize);
        var root = app.MapGroup("/api");
        root.MapGet("/healthz", api.Health);
        root.MapGet("/health", api.Health);
        api.MapAgents(root);
        api.MapProviders(root);
        foreach (var group in new[] { root, root.MapGroup("/agents/{agentId}") })
        {
            api.MapChats(group);
            api.MapConsole(group);
            api.MapApprovals(group);
            api.MapWorkspace(group);
            api.MapSkills(group);
            api.MapUsage(group);
            api.MapAgentStats(group);
            if (tasks is not null)
            {
                api.MapInbox(group, tasks.Inbox);
                api.MapTasks(group, tasks);
            }
        }
        return app;
    }

    private object Health() => new { status = "ok", uptime_seconds = _uptime.Elapsed.TotalSeconds };

    private bool Authorized(HttpRequest request)
    {
        var header = request.Headers.Authorization;
        return header.Count == 1 && AuthenticationHeaderValue.TryParse(header[0], out var value) &&
            value.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase) && value.Parameter is { } supplied &&
            CryptographicOperations.FixedTimeEquals(_token, Encoding.UTF8.GetBytes(supplied));
    }

    private static bool IsLocal(HttpContext context)
    {
        var request = context.Request;
        var host = request.Host;
        if (context.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address) ||
            !(host.Host == "127.0.0.1" || host.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) ||
            (host.Port ?? 80) != context.Connection.LocalPort)
            return false;
        if (request.Headers.TryGetValue("Origin", out var origin) &&
            (origin.Count != 1 || !string.Equals(origin[0], $"http://{host}", StringComparison.OrdinalIgnoreCase)))
            return false;
        return !string.Equals(request.Headers["Sec-Fetch-Site"], "cross-site", StringComparison.OrdinalIgnoreCase);
    }

    private async Task Authorize(HttpContext context, RequestDelegate next)
    {
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        try
        {
            if (!IsLocal(context))
                throw new Fault(403, "Use a local client or the same loopback origin.");
            var request = context.Request;
            var health = HttpMethods.IsGet(request.Method) && request.Path.Value is "/api/healthz" or "/api/health";
            if (!health && !Authorized(request))
            {
                response.Headers.WWWAuthenticate = "Bearer";
                throw new Fault(401, "A valid bearer token is required.");
            }
            await next(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Detaching an HTTP subscriber never cancels a running conversation.
        }
        catch (Exception ex) when (!response.HasStarted)
        {
            var (status, detail) = ex switch
            {
                Fault fault => (fault.Status, fault.Message),
                BadHttpRequestException bad => (bad.StatusCode, "Invalid HTTP request."),
                JsonException or ArgumentException or FormatException or InvalidDataException =>
                    (400, "Invalid request data."),
                UnauthorizedAccessException => (403, "This operation is not permitted."),
                FileNotFoundException or DirectoryNotFoundException or KeyNotFoundException =>
                    (404, "The requested resource was not found."),
                ChatBusyException or InvalidOperationException => (409, "The resource is busy or has changed."),
                IOException => (409, "The workspace file is unavailable or exceeds its size limit."),
                _ => (500, "The local host could not complete this operation.")
            };
            response.StatusCode = status;
            await response.WriteAsJsonAsync(new { detail });
        }
    }

    private sealed class Fault(int status, string message) : Exception(message)
    {
        internal int Status { get; } = status;
    }

    private static string? Query(HttpContext context, string name)
    {
        var values = context.Request.Query[name];
        if (values.Count > 1)
            throw new Fault(400, $"Supply {name} once.");
        return values.Count == 1 ? values[0] : null;
    }

    private static string? Field(JsonElement body, string name, int maximum = 512)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new Fault(400, "The request body must be an object.");
        if (!body.TryGetProperty(name, out var item) || item.ValueKind == JsonValueKind.Null)
            return null;
        if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } value || value.Length > maximum)
            throw new Fault(400, $"Invalid {name}.");
        return value;
    }

    private static string Required(JsonElement body, string name, int maximum = 512) =>
        Field(body, name, maximum) is { } value && !string.IsNullOrWhiteSpace(value)
            ? value : throw new Fault(400, $"Provide {name}.");

    private static bool Bool(JsonElement body, string name, bool fallback = false)
    {
        if (body.ValueKind != JsonValueKind.Object)
            throw new Fault(400, "The request body must be an object.");
        if (!body.TryGetProperty(name, out var item))
            return fallback;
        return item.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw new Fault(400, $"Invalid {name}.")
        };
    }

    private static string? Scope(HttpContext context) =>
        context.Request.RouteValues["agentId"]?.ToString() ??
        Query(context, "agent_id") ?? context.Request.Headers["X-Agent-Id"].FirstOrDefault();

    private AgentProfile Agent(HttpContext context)
    {
        var agents = _store.Agents();
        var selected = Scope(context);
        if (selected is not null)
            return agents.FirstOrDefault(a => a.Id == selected) ?? throw new Fault(404, "Agent not found.");
        var active = _store.Setting("active-agent") ?? "default";
        return agents.FirstOrDefault(a => a.Id == active) ?? agents.FirstOrDefault() ??
            throw new Fault(404, "No agent is configured.");
    }

    private ChatSpec Chat(HttpContext context, string chatId)
    {
        var chat = _store.GetChat(chatId);
        return chat is not null && chat.AgentId == Agent(context).Id ? chat : throw new Fault(404, "Chat not found.");
    }
}
