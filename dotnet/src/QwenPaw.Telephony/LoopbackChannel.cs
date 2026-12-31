using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

/// <summary>A private, loopback-only listener with one active receive generation per adapter.</summary>
public abstract class LoopbackChannel : ITextChannel
{
    private readonly int _port;
    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private volatile Uri? _address;
    private bool _running;
    private bool _disposed;

    private protected LoopbackChannel(int port)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);
        _port = port;
    }

    public Uri? Address => _address;
    public abstract string Name { get; }
    public abstract Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default);
    private protected abstract Task HandleAsync(HttpContext context, IChannelHandler handler, CancellationToken ct);
    private protected virtual void Stopped() { }
    protected virtual void DisposeResources() { }

    public async Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_running) throw new InvalidOperationException("The listener is already running.");
            _running = true;
        }

        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
            var token = lifetime.Token;
            await using var app = Build(handler, token);
            await app.StartAsync(token);
            try
            {
                _address = new Uri(app.Urls.Single());
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                _address = null;
                await lifetime.CancelAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await app.StopAsync(deadline.Token);
            }
        }
        finally
        {
            try { Stopped(); }
            finally
            {
                lock (_gate)
                {
                    _running = false;
                    if (_disposed) Release();
                }
            }
        }
    }

    internal WebApplication Build(IChannelHandler handler, CancellationToken lifetime,
        Microsoft.AspNetCore.Connections.IConnectionListenerFactory? transport = null)
    {
        // Do not import environment endpoints, forwarded headers, application settings or request logging.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            Args = [],
            ApplicationName = typeof(LoopbackChannel).Assembly.GetName().Name
        });
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, _port);
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 1024 * 1024;
            options.Limits.MaxConcurrentConnections = 128;
            options.Limits.MaxConcurrentUpgradedConnections = 64;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
        });
        if (transport != null) builder.Services.AddSingleton(transport);
        builder.Services.AddRouting();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseWebSockets();
        app.Run(async context =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime, context.RequestAborted);
            try
            {
                if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress))
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                else
                    await HandleAsync(context, handler, linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                context.Abort();
            }
            catch (Exception ex)
            {
                if (context.Response.HasStarted)
                    context.Abort();
                else
                {
                    context.Response.Clear();
                    context.Response.StatusCode = ex is BadHttpRequestException bad
                        ? bad.StatusCode : StatusCodes.Status500InternalServerError;
                }
            }
        });
        return app;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            if (!_running) Release();
            else _stop.Cancel();
        }
    }

    private void Release()
    {
        _stop.Dispose();
        DisposeResources();
    }
}
