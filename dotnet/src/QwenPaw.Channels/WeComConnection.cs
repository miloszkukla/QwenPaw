using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;

namespace QwenPaw.Channels;

// Native reply identifiers are valid only on the socket that received the callback.
internal sealed class WeComConnection(WebSocket socket, TimeSpan timeout, CancellationToken disconnected)
{
    private sealed record Pending(string Id, TaskCompletionSource<JsonElement> Response);

    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly SemaphoreSlim _delivery = new(1, 1);
    private readonly ConcurrentDictionary<ChannelTarget, string> _routes = new();
    private readonly Queue<ChannelTarget> _order = new();
    private readonly ConcurrentDictionary<string, byte> _pings = new(StringComparer.Ordinal);
    private Pending? _pending;

    internal async Task SubscribeAsync(string botId, string secret)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(disconnected);
        deadline.CancelAfter(timeout);
        string request = "aibot_subscribe_" + Guid.NewGuid().ToString("N");
        var frame = new
        {
            cmd = "aibot_subscribe",
            headers = new { req_id = request },
            body = new { bot_id = botId, secret }
        };
        try
        {
            await ChannelTransport.SendAsync(socket, frame, deadline.Token);
            while (await ChannelTransport.ReadAsync(socket, deadline.Token) is { } reply)
            {
                if (reply.Text("cmd") is not (null or "aibot_subscribe") ||
                    reply.Field("headers").Text("req_id") != request)
                    continue;
                if (reply.Number("errcode") != 0)
                    throw new UnauthorizedAccessException("WeCom subscription rejected.");
                return;
            }
            throw new WebSocketException("WeCom closed the connection before subscription.");
        }
        catch (OperationCanceledException) when (!disconnected.IsCancellationRequested)
        {
            throw new TimeoutException("WeCom subscription timed out.");
        }
    }

    internal async Task HeartbeatAsync(TimeSpan interval, TimeProvider clock)
    {
        using var timer = new PeriodicTimer(interval, clock);
        while (await timer.WaitForNextTickAsync(disconnected))
        {
            // Let the owning receive loop replace a silent socket, without replaying any sends.
            if (_pings.Count >= 2)
                return;
            var id = "ping_" + Guid.NewGuid().ToString("N");
            _pings.TryAdd(id, 0);
            await WriteAsync(new { cmd = "ping", headers = new { req_id = id } }, disconnected);
        }
    }

    internal void Complete(JsonElement frame)
    {
        if (frame.Field("headers").Text("req_id") is not { } id)
            return;
        if (frame.Number("errcode") == 0 && _pings.TryRemove(id, out _))
        {
            _pings.Clear();
            return;
        }
        var pending = Volatile.Read(ref _pending);
        if (pending != null && pending.Id == id)
            pending.Response.TrySetResult(frame);
    }

    internal ChannelTarget Bind(string conversation, string requestId)
    {
        var target = new ChannelTarget(conversation, "wecom:reply:" + Guid.NewGuid().ToString("N"));
        _routes[target] = requestId;
        _order.Enqueue(target);
        if (_order.Count > 2000)
            _routes.TryRemove(_order.Dequeue(), out _);
        return target;
    }

    internal async Task<IReadOnlyList<string>> SendAsync(
        ChannelTarget target, string text, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(disconnected, cancellationToken);
        var token = lifetime.Token;
        try
        {
            await _delivery.WaitAsync(token);
            try
            {
                string? replyId = null;
                if (target.ThreadId != null && !_routes.TryGetValue(target, out replyId))
                    throw new InvalidOperationException("The WeCom callback target is unknown or expired.");

                var receipts = new List<string>();
                foreach (string part in ChannelTransport.Chunks(text, 3000))
                {
                    string id = replyId ?? "aibot_send_msg_" + Guid.NewGuid().ToString("N");
                    string stream = Guid.NewGuid().ToString("N");
                    object body = replyId == null
                        ? new { chatid = target.ConversationId, msgtype = "markdown", markdown = new { content = part } }
                        : new { msgtype = "stream", stream = new { id = stream, content = part, finish = true } };
                    string command = replyId == null ? "aibot_send_msg" : "aibot_respond_msg";
                    try
                    {
                        var response = await RequestAsync(command, id, body, token);
                        receipts.Add(response.Field("body").Text("msgid") ?? (replyId == null ? id : stream));
                    }
                    catch
                    {
                        // A late native acknowledgement must never complete another send on this route.
                        _routes.TryRemove(target, out _);
                        throw;
                    }
                }
                return receipts;
            }
            finally
            {
                _delivery.Release();
            }
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new IOException("WeCom disconnected. Delivery status is unknown.");
        }
    }

    private async Task<JsonElement> RequestAsync(string command, string id, object body, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var pending = new Pending(id, new(TaskCreationOptions.RunContinuationsAsynchronously));
        Volatile.Write(ref _pending, pending);
        try
        {
            await WriteAsync(new { cmd = command, headers = new { req_id = id }, body }, deadline.Token);
            var response = await pending.Response.Task.WaitAsync(deadline.Token);
            if (response.Number("errcode") != 0)
                throw new IOException("WeCom rejected the message.");
            return response;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("WeCom acknowledgement timed out. Delivery status is unknown.");
        }
        finally
        {
            Volatile.Write(ref _pending, null);
        }
    }

    private async Task WriteAsync(object frame, CancellationToken token)
    {
        await _writer.WaitAsync(token);
        try
        {
            await ChannelTransport.SendAsync(socket, frame, token);
        }
        finally
        {
            _writer.Release();
        }
    }
}
