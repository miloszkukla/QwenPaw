using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels;

// Serialize native writes and route changes so a clear cannot race a terminal reply.
internal sealed class XiaoYiConnection(WebSocket socket, string agent, TimeSpan interval,
    Action<string> remember, CancellationToken disconnected)
{
    private sealed record Pending(XiaoYiRoute Route, string EventId, long Started);

    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Dictionary<ChannelTarget, Pending> _routes = [];

    internal async Task<ChannelTarget> BindAsync(XiaoYiRequest request)
    {
        await _writer.WaitAsync(disconnected);
        try
        {
            if (_routes.Count >= 4096)
                throw new IOException("XiaoYi has too many unfinished tasks.");
            var target = new ChannelTarget(request.Session, "xiaoyi:reply:" + Guid.NewGuid().ToString("N"));
            var route = new XiaoYiRoute(request.Session, request.TaskId, request.RequestId);
            _routes.Add(target, new(route, request.EventId!, Stopwatch.GetTimestamp()));
            await WriteAsync(route.Status(agent, "working", "Working..."), disconnected);
            return target;
        }
        finally
        {
            _writer.Release();
        }
    }

    internal async Task ControlAsync(XiaoYiRequest request)
    {
        await _writer.WaitAsync(disconnected);
        try
        {
            var route = new XiaoYiRoute(request.Session, request.RequestId, request.RequestId);
            var status = new { state = request.Control };
            object result = request.Control == "canceled" ? new { status, id = request.RequestId } : new { status };
            await WriteAsync(route.Response(agent, result), disconnected);

            // tasks/cancel acknowledges the gateway only. It does not cancel the host's agent.
            if (request.Control == "cleared")
            {
                foreach (var target in _routes.Keys.Where(t => t.ConversationId == request.Session).ToArray())
                    _routes.Remove(target);
            }
        }
        finally
        {
            _writer.Release();
        }
    }

    internal async Task HeartbeatAsync()
    {
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(disconnected))
        {
            await _writer.WaitAsync(disconnected);
            try
            {
                var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                await WriteAsync(new
                {
                    msgType = "heartbeat", agentId = agent, msgDetail = JsonSerializer.Serialize(new { timestamp })
                }, disconnected);

                foreach (var task in _routes.Values)
                {
                    if (Stopwatch.GetElapsedTime(task.Started) < TimeSpan.FromHours(1))
                        await WriteAsync(task.Route.Status(agent, "working", "Working..."), disconnected);
                }
            }
            catch (IOException)
            {
                // A failed heartbeat ends this socket so the listener can reconnect.
                return;
            }
            finally
            {
                _writer.Release();
            }
        }
    }

    internal async Task<IReadOnlyList<string>> FinishAsync(ChannelTarget target, string? text, string state,
        CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnected, cancellationToken);
        var token = lifetime.Token;
        await _writer.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            // The gateway doesn't acknowledge writes. Never replay a possibly delivered sequence.
            if (!_routes.Remove(target, out var pending))
                throw new InvalidOperationException("XiaoYi reply target is unknown, expired or already finished.");
            remember(pending.EventId);
            var route = pending.Route;
            var receipts = new List<string>(1);
            if (text != null)
            {
                string artifact = XiaoYiRoute.ArtifactId();
                int sent = 0;
                foreach (var chunk in ChannelTransport.Chunks(text, 4000))
                {
                    sent += chunk.Length;
                    await WriteAsync(route.Artifact(agent, artifact, chunk, sent == text.Length), token);
                }
                receipts.Add(artifact);
            }

            await WriteAsync(route.Status(agent, state, state == "completed" ? "Done" : ""), token);
            await WriteAsync(route.Artifact(agent, XiaoYiRoute.ArtifactId(), "", true, final: true), token);
            return receipts;
        }
        finally
        {
            _writer.Release();
        }
    }

    internal async Task DrainAsync()
    {
        await _writer.WaitAsync();
        _routes.Clear();
        _writer.Release();
    }

    private async Task WriteAsync(object frame, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await ChannelTransport.SendAsync(socket, frame, deadline.Token);
        }
        catch (Exception ex) when (ex is WebSocketException or IOException or OperationCanceledException)
        {
            token.ThrowIfCancellationRequested();
            throw new IOException("XiaoYi write failed. Delivery status is unknown.");
        }
    }
}
