using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using QwenPaw.Channels;

namespace QwenPaw.Telephony;

internal sealed class TwilioCall : IDisposable
{
    private sealed record Turn(IncomingMessage Message, CancellationToken Token);

    private readonly CancellationTokenSource _ended;
    private readonly CancellationToken _lifetime;
    private readonly SemaphoreSlim _writer = new(1, 1);
    private readonly Channel<Turn> _inbox = Channel.CreateBounded<Turn>(8);
    private readonly string _generation = "voice:g" + Guid.NewGuid().ToString("N");
    private CancellationTokenSource? _turn;
    private ChannelTarget? _target;
    private WebSocket _socket = null!;

    internal TwilioCall(TwilioTicket ticket, CancellationToken ct)
    {
        Ticket = ticket;
        _ended = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _lifetime = _ended.Token;
    }

    internal TwilioTicket Ticket { get; }
    internal ChannelTarget? Target => Volatile.Read(ref _target);

    internal async Task RunAsync(WebSocket socket, IChannelHandler handler)
    {
        _socket = socket;
        var dispatch = DispatchAsync(handler);
        var receive = ReceiveAsync();
        var status = WebSocketCloseStatus.NormalClosure;
        try
        {
            var completed = await Task.WhenAny(receive, dispatch);
            if (completed == receive)
                status = await receive;
            else
                await dispatch;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (WebSocketException) { }
        finally
        {
            End();
            await Task.WhenAll(receive, dispatch).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _turn?.Dispose();
            await CloseAsync(status);
        }
    }

    private async Task DispatchAsync(IChannelHandler handler)
    {
        await foreach (var turn in _inbox.Reader.ReadAllAsync(_lifetime))
        {
            if (turn.Token.IsCancellationRequested)
                continue;
            try
            {
                await handler.HandleAsync(turn.Message, turn.Token);
            }
            catch (OperationCanceledException) when (turn.Token.IsCancellationRequested) { }
        }
    }

    private async Task<WebSocketCloseStatus> ReceiveAsync()
    {
        var buffer = new byte[65536];
        using var setupDeadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        setupDeadline.CancelAfter(TimeSpan.FromSeconds(10));
        bool setup = false;
        long sequence = 0;
        var options = new JsonDocumentOptions { MaxDepth = 16, AllowDuplicateProperties = false };
        try
        {
            while (true)
            {
                int count = 0;
                WebSocketReceiveResult part;
                do
                {
                    if (count == buffer.Length)
                        return WebSocketCloseStatus.MessageTooBig;
                    part = await _socket.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count),
                        setup ? _lifetime : setupDeadline.Token);
                    if (part.MessageType == WebSocketMessageType.Close)
                        return WebSocketCloseStatus.NormalClosure;
                    if (part.MessageType != WebSocketMessageType.Text)
                        return WebSocketCloseStatus.InvalidMessageType;
                    count += part.Count;
                } while (!part.EndOfMessage);

                using var document = JsonDocument.Parse(buffer.AsMemory(0, count), options);
                var frame = document.RootElement;
                if (frame.ValueKind != JsonValueKind.Object || Text(frame, "type") is not { Length: > 0 } type)
                    return WebSocketCloseStatus.PolicyViolation;
                if (!setup)
                {
                    if (type != "setup" || Text(frame, "callSid") != Ticket.Sid ||
                        !Matches(frame, "from", Ticket.From) || !Matches(frame, "to", Ticket.To) ||
                        !Matches(frame, "accountSid", Ticket.Account))
                        return WebSocketCloseStatus.PolicyViolation;
                    setup = true;
                    continue;
                }
                if (type == "setup")
                    return WebSocketCloseStatus.PolicyViolation;
                if (type == "interrupt")
                {
                    await RevokeAsync();
                    continue;
                }
                if (type != "prompt" || frame.TryGetProperty("last", out var last) && last.ValueKind != JsonValueKind.True)
                    continue;

                var text = Text(frame, "voicePrompt");
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                await RevokeAsync();
                _turn = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
                var target = new ChannelTarget(Ticket.To, "voice:reply:" + Guid.NewGuid().ToString("N"));
                var message = new IncomingMessage("voice", $"{_generation}:{++sequence}", Ticket.From,
                    "voice:" + Ticket.Sid, target, text, false);
                Volatile.Write(ref _target, target);
                if (!_inbox.Writer.TryWrite(new Turn(message, _turn.Token)))
                    return (WebSocketCloseStatus)1013;
            }
        }
        catch (JsonException)
        {
            return WebSocketCloseStatus.InvalidPayloadData;
        }
        catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested && setupDeadline.IsCancellationRequested)
        {
            return WebSocketCloseStatus.PolicyViolation;
        }
    }

    private static string? Text(JsonElement frame, string name) =>
        frame.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private static bool Matches(JsonElement frame, string name, string expected) =>
        !frame.TryGetProperty(name, out _) || Text(frame, name) == expected;

    private async Task RevokeAsync()
    {
        Interlocked.Exchange(ref _target, null);
        if (_turn != null)
        {
            await _turn.CancelAsync();
            _turn.Dispose();
            _turn = null;
        }
    }

    internal async Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { type = "text", token = text, last = true });
        await _writer.WaitAsync(deadline.Token);
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            // The relay cannot confirm a write. Consume the target before the first byte is sent.
            var pending = Target;
            if (pending != target || !ReferenceEquals(Interlocked.CompareExchange(ref _target, null, pending), pending))
                throw new InvalidOperationException("Voice turn is no longer active.");
            await _socket.SendAsync(new ArraySegment<byte>(payload), WebSocketMessageType.Text, true, deadline.Token);
            return [target.ThreadId!];
        }
        finally
        {
            _writer.Release();
        }
    }

    internal void End()
    {
        Interlocked.Exchange(ref _target, null);
        try { _ended.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private async Task CloseAsync(WebSocketCloseStatus status)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await _writer.WaitAsync(deadline.Token);
            try
            {
                if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                    await _socket.CloseOutputAsync(status, "", deadline.Token);
            }
            finally
            {
                _writer.Release();
            }
        }
        catch (OperationCanceledException) { _socket.Abort(); }
        catch (WebSocketException) { _socket.Abort(); }
    }

    public void Dispose()
    {
        End();
        _ended.Dispose();
    }
}
