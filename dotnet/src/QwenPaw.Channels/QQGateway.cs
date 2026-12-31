using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;

namespace QwenPaw.Channels;

internal sealed class QQGateway
{
    // Public guild messages, guild DMs and group/C2C messages.
    private const int Intents = (1 << 30) | (1 << 12) | (1 << 25);
    private string? _session;
    private long _sequence = -1;

    internal long? Sequence => Interlocked.Read(ref _sequence) is long value && value >= 0 ? value : null;

    // Returns true only when the server invalidates the session and requests a fresh Identify.
    internal async Task<bool> ListenAsync(WebSocket socket, string token,
        Func<JsonElement, CancellationToken, Task> admit, CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var queue = Channel.CreateBounded<JsonElement>(64);
        var delivery = DeliverAsync(queue.Reader, admit, lifetime, cancellationToken);
        try
        {
            lifetime.CancelAfter(TimeSpan.FromSeconds(30));
            var hello = await ChannelTransport.ReadAsync(socket, lifetime.Token);
            lifetime.CancelAfter(Timeout.InfiniteTimeSpan);
            if (hello is null)
                return false;
            if (hello.Value.Number("op") != 10 ||
                hello.Value.Field("d").Number("heartbeat_interval") is not long interval ||
                interval is <= 0 or > int.MaxValue)
                throw new InvalidDataException("Invalid QQ Gateway heartbeat interval.");

            string authorization = $"QQBot {token}";
            object login = _session != null && Sequence != null
                ? new { op = 6, d = new { token = authorization, session_id = _session, seq = Sequence } }
                : new { op = 2, d = new { token = authorization, intents = Intents, shard = new[] { 0, 1 } } };
            await ChannelTransport.SendAsync(socket, login, lifetime.Token);
            return await PumpAsync(socket, queue.Writer, (int)interval, lifetime);
        }
        catch (WebSocketException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            queue.Writer.TryComplete();
            await delivery;
        }
    }

    private async Task<bool> PumpAsync(WebSocket socket, ChannelWriter<JsonElement> writer,
        int interval, CancellationTokenSource lifetime)
    {
        var token = lifetime.Token;
        var heartbeat = Task.Delay(interval, token);
        var read = ChannelTransport.ReadAsync(socket, token);
        bool waiting = false;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (await Task.WhenAny(heartbeat, read) == heartbeat)
                {
                    if (waiting)
                        return false;
                    await ChannelTransport.SendAsync(socket, new { op = 1, d = Sequence }, token);
                    waiting = true;
                    heartbeat = Task.Delay(interval, token);
                    continue;
                }

                if (await read is not { } packet)
                    return false;
                switch (packet.Number("op"))
                {
                    case 0:
                        // Reconnect on backpressure. Resume starts after the last successful handoff.
                        if (!writer.TryWrite(packet))
                            return false;
                        break;
                    case 1:
                        await ChannelTransport.SendAsync(socket, new { op = 1, d = Sequence }, token);
                        break;
                    case 7:
                        return false;
                    case 9:
                        return packet.Field("d").ValueKind != JsonValueKind.True;
                    case 11:
                        waiting = false;
                        break;
                }
                read = ChannelTransport.ReadAsync(socket, token);
            }
        }
        finally
        {
            await lifetime.CancelAsync();
            await ((Task)read).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task DeliverAsync(ChannelReader<JsonElement> reader, Func<JsonElement, CancellationToken, Task> admit,
        CancellationTokenSource lifetime, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in reader.ReadAllAsync(cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                long seq = packet.Number("s") ?? throw new InvalidDataException("QQ dispatch sequence missing.");
                if (seq <= Sequence)
                    continue;
                switch (packet.Text("t"))
                {
                    case "READY":
                        _session = packet.Field("d").Text("session_id");
                        if (string.IsNullOrWhiteSpace(_session))
                            throw new InvalidDataException("QQ session ID missing.");
                        break;
                    case "RESUMED":
                        break;
                    default:
                        if (_session == null)
                            throw new InvalidDataException("QQ dispatched an event before authentication.");
                        await admit(packet, cancellationToken);
                        break;
                }
                Interlocked.Exchange(ref _sequence, seq);
            }
        }
        catch
        {
            await lifetime.CancelAsync();
            throw;
        }
    }
}
