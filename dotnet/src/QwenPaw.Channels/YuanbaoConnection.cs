using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;

namespace QwenPaw.Channels;

internal sealed class YuanbaoConnection(WebSocket socket, string bot, CancellationToken stopping)
{
    private sealed record Pending(string Command, TaskCompletionSource<bool> Completion);

    private readonly ConcurrentDictionary<string, Pending> _pending = [];
    private readonly Dictionary<string, string> _routes = [];
    private readonly Queue<string> _routeOrder = [];
    private readonly SemaphoreSlim _writer = new(1, 1);
    private int _sequence;
    private int _unanswered;
    private volatile int _interval = 5;

    internal static (bool Group, string Destination) Destination(string conversation)
    {
        bool group = conversation.StartsWith("group:", StringComparison.Ordinal);
        if (!group && !conversation.StartsWith("dm:", StringComparison.Ordinal))
            throw new ArgumentException("Expected a Yuanbao group: or dm: conversation.");
        string destination = conversation[(group ? 6 : 3)..];
        if (destination.Length == 0 || destination.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
            throw new ArgumentException("Invalid Yuanbao destination.");
        return (group, destination);
    }

    internal void ValidateReply(ChannelTarget target)
    {
        if (target.ThreadId == null) return;
        lock (_routes)
        {
            if (!_routes.TryGetValue(target.ThreadId, out var conversation) || conversation != target.ConversationId)
                throw new UnauthorizedAccessException("Unknown or expired Yuanbao reply route.");
        }
    }

    internal async Task BindAsync(string source, string token, CancellationToken startup)
    {
        var request = YuanbaoFrame.Bind(bot, source, token);
        await WriteAsync(request, startup);
        var response = await ReadAsync(startup);
        if (response.Type != 1 || response.Command != request.Command ||
            response.Id.Length != 0 && response.Id != request.Id || !Authenticated(response))
            throw new IOException("Yuanbao authentication rejected.");
    }

    private static bool Authenticated(YuanbaoFrame frame) =>
        frame.Status is 0 or 41101 && frame.Code is 0 or 41101;

    internal async Task PumpAsync(Func<byte[], IncomingMessage?> parse, Func<IncomingMessage, Task> admit,
        CancellationTokenSource lifetime)
    {
        // Keep the socket reader free to complete replies sent from the handler.
        var queue = Channel.CreateBounded<IncomingMessage>(new BoundedChannelOptions(64)
        {
            SingleReader = true,
            SingleWriter = true
        });
        using var abort = stopping.Register(socket.Abort);
        Task[] tasks = [DispatchAsync(queue.Reader, admit), HeartbeatAsync(), ReadLoopAsync(queue.Writer, parse)];
        try
        {
            var completed = await Task.WhenAny(tasks);
            await completed;
        }
        catch (Exception ex) when (stopping.IsCancellationRequested &&
            ex is ObjectDisposedException or WebSocketException or IOException)
        {
            throw new OperationCanceledException(stopping);
        }
        finally
        {
            await lifetime.CancelAsync();
            await Task.WhenAll(tasks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task DispatchAsync(ChannelReader<IncomingMessage> reader, Func<IncomingMessage, Task> admit)
    {
        await foreach (var message in reader.ReadAllAsync(stopping))
        {
            stopping.ThrowIfCancellationRequested();
            string key = Guid.NewGuid().ToString("N");
            lock (_routes)
            {
                _routes.Add(key, message.Target.ConversationId);
                _routeOrder.Enqueue(key);
                if (_routeOrder.Count > 4096) _routes.Remove(_routeOrder.Dequeue());
            }
            await admit(message with { Target = message.Target with { ThreadId = key } });
        }
    }

    private async Task ReadLoopAsync(ChannelWriter<IncomingMessage> queue, Func<byte[], IncomingMessage?> parse)
    {
        while (true)
        {
            var frame = await ReadAsync(stopping);
            if (frame.Type == 2)
            {
                // A push ACK reports receipt of a frame, including a denied or malformed message.
                if (frame.NeedsAck)
                    await WriteAsync(new(3, frame.Command, frame.Module, frame.Id, []), stopping);
                if (frame.Command == "kickout")
                    throw new IOException("Yuanbao ended the session.");
                if (parse(frame.Data) is { } message && !queue.TryWrite(message))
                    throw new IOException("Yuanbao receive queue overflow.");
            }
            else if (frame.Type == 1)
            {
                if (frame.Command == "ping")
                {
                    if (frame.Status != 0) throw new IOException("Yuanbao heartbeat rejected.");
                    if (frame.Code > 0) _interval = Math.Clamp(frame.Code, 1, 300);
                    Interlocked.Exchange(ref _unanswered, 0);
                }
                else if (frame.Command == "auth-bind" && !Authenticated(frame))
                    throw new IOException("Yuanbao session expired.");
                else if (_pending.TryGetValue(frame.Id, out var pending) && frame.Command == pending.Command)
                    pending.Completion.TrySetResult(frame.Status == 0 && frame.Code == 0);
            }
        }
    }

    private async Task HeartbeatAsync()
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(_interval), stopping);
            if (Interlocked.Increment(ref _unanswered) > 2)
                throw new IOException("Yuanbao missed two heartbeats.");
            await WriteAsync(new(0, "ping", YuanbaoFrame.Access, Guid.NewGuid().ToString("N"), []), stopping);
        }
    }

    internal async Task<string> SendAsync(bool group, string destination, string text, CancellationToken ct)
    {
        var request = YuanbaoFrame.Message(group, destination, bot, text);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        var pending = new Pending(request.Command, new(TaskCreationOptions.RunContinuationsAsynchronously));
        if (!_pending.TryAdd(request.Id, pending))
            throw new InvalidOperationException("Duplicate Yuanbao request ID.");
        try
        {
            await WriteAsync(request, timeout.Token);
            if (!await pending.Completion.Task.WaitAsync(timeout.Token))
                throw new IOException("Yuanbao rejected the message.");
            return request.Id;
        }
        catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            throw new IOException("Yuanbao delivery status is unknown.");
        }
        finally
        {
            _pending.TryRemove(request.Id, out _);
        }
    }

    private async Task WriteAsync(YuanbaoFrame frame, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await _writer.WaitAsync(timeout.Token);
        try
        {
            var data = frame.Encode(++_sequence);
            await socket.SendAsync(new ArraySegment<byte>(data), WebSocketMessageType.Binary, true, timeout.Token);
        }
        finally
        {
            _writer.Release();
        }
    }

    private async Task<YuanbaoFrame> ReadAsync(CancellationToken ct)
    {
        byte[] buffer = new byte[8192];
        using var data = new MemoryStream();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            if (part.MessageType == WebSocketMessageType.Close)
                throw new IOException("Yuanbao closed the connection.");
            if (part.MessageType != WebSocketMessageType.Binary || data.Length + part.Count > YuanbaoFrame.Limit)
                throw new InvalidDataException("Invalid Yuanbao WebSocket frame.");
            data.Write(buffer, 0, part.Count);
            if (part.EndOfMessage)
                return YuanbaoFrame.Decode(data.ToArray());
        }
    }
}
