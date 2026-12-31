using System.Globalization;
using System.Threading.Channels;

namespace QwenPaw.Channels;

public sealed partial class MqttChannel
{
    private sealed class Connection(MqttChannel owner, Stream stream, CancellationTokenSource lifetime)
    {
        private sealed record Delivery(IncomingMessage? Message, int Qos, ushort Id, bool Release = false);
        private sealed class Pending(ushort id)
        {
            internal ushort Id => id;
            internal bool Released;
            internal TaskCompletionSource Receipt { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private readonly Channel<Delivery> _inbox = Channel.CreateBounded<Delivery>(32);
        private readonly CancellationToken _token = lifetime.Token;
        private readonly SemaphoreSlim _writes = new(1, 1);
        private readonly SemaphoreSlim _publishing = new(1, 1);
        private Pending? _pending;
        private Task[] _workers = [];
        private int _ping;
        private bool _writeFailed;

        internal async Task SubscribeAsync(CancellationToken token)
        {
            var connect = MqttPacket.Connect(owner._clientId, owner._clean, owner._username, owner._password);
            await stream.WriteAsync(connect, token);
            var connack = await MqttPacket.ReadAsync(stream, token);
            if (connack.Header != 0x20 || connack.Body is not [0 or 1, 0] || owner._clean && connack.Body[0] != 0)
                throw new InvalidDataException("MQTT connection refused or invalid CONNACK.");
            if (connack.Body[0] == 0) owner._accepted.Clear();

            ushort id = owner.NextId();
            await stream.WriteAsync(MqttPacket.Subscribe(id, owner._subscribe, owner._qos), token);
            while (true)
            {
                var packet = await MqttPacket.ReadAsync(stream, token);
                if (packet.Header == 0x90)
                {
                    if (packet.PacketId(3) != id || packet.Body[2] > owner._qos)
                        throw new InvalidDataException("MQTT subscription refused or invalid SUBACK.");
                    return;
                }
                // MQTT permits delivery before SUBACK, including resumed broker sessions.
                Queue(packet);
            }
        }

        internal async Task RunAsync(IChannelHandler handler)
        {
            // The read loop must service receipts while a handler is awaiting its own reply.
            _workers = [ReadAsync(), DispatchAsync(handler), PingAsync()];
            var completed = await Task.WhenAny(_workers);
            await completed;
        }

        internal async Task StopAsync()
        {
            bool disconnect = _token.IsCancellationRequested;
            await lifetime.CancelAsync();
            await Task.WhenAll(_workers).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await _publishing.WaitAsync();
            _publishing.Release();
            if (disconnect && !_writeFailed)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await stream.WriteAsync(new byte[] { 0xe0, 0 }, timeout.Token);
            }
        }

        private void Queue(MqttPacket packet)
        {
            Delivery delivery;
            if (packet.Header == 0x62)
            {
                delivery = new(null, 2, packet.PacketId(), Release: true);
            }
            else if ((packet.Header >> 4) == 3)
            {
                var (topic, qos, id, offset) = packet.Publication();
                if (qos > owner._qos) throw new InvalidDataException("Unexpected MQTT delivery QoS.");
                var message = owner.Parse(topic, packet.Body.AsSpan(offset));
                if (message == null && qos == 0) return;
                delivery = new(message, qos, id);
            }
            else
            {
                throw new InvalidDataException("Unexpected MQTT control packet.");
            }
            if (!_inbox.Writer.TryWrite(delivery))
                throw new IOException("MQTT message queue is full.");
        }

        private async Task DispatchAsync(IChannelHandler handler)
        {
            await foreach (var delivery in _inbox.Reader.ReadAllAsync(_token))
            {
                _token.ThrowIfCancellationRequested();
                ushort id = delivery.Id;
                if (delivery.Release)
                {
                    owner._accepted.Remove(id);
                    await WriteAsync(MqttPacket.Ack(0x70, id), _token);
                    continue;
                }

                // QoS 2 method B: accept before PUBREC, then remember only the ID until PUBREL.
                if (delivery.Message != null && (delivery.Qos != 2 || !owner._accepted.Contains(id)))
                    await handler.HandleAsync(delivery.Message, _token);
                if (delivery.Qos == 1)
                    await WriteAsync(MqttPacket.Ack(0x40, id), _token);
                if (delivery.Qos == 2)
                {
                    owner._accepted.Add(id);
                    await WriteAsync(MqttPacket.Ack(0x50, id), _token);
                }
            }
        }

        private async Task ReadAsync()
        {
            while (true)
            {
                _token.ThrowIfCancellationRequested();
                var packet = await MqttPacket.ReadAsync(stream, _token);
                if (packet.Header == 0xd0 && packet.Body.Length == 0)
                {
                    Interlocked.Exchange(ref _ping, 0);
                    continue;
                }
                if (packet.Header is not (0x40 or 0x50 or 0x70))
                {
                    Queue(packet);
                    continue;
                }

                ushort id = packet.PacketId();
                var pending = Volatile.Read(ref _pending);
                if (pending == null || pending.Id != id) continue;
                if (packet.Header == 0x50 && owner._qos == 2)
                {
                    await WriteAsync(MqttPacket.Ack(0x62, id), _token);
                    pending.Released = true;
                }
                else if (packet.Header == 0x40 && owner._qos == 1 ||
                    packet.Header == 0x70 && owner._qos == 2 && pending.Released)
                {
                    pending.Receipt.TrySetResult();
                }
                else throw new InvalidDataException("Unexpected MQTT acknowledgement.");
            }
        }

        private async Task PingAsync()
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(25));
            while (await timer.WaitForNextTickAsync(_token))
            {
                if (Interlocked.Exchange(ref _ping, 1) != 0)
                    throw new TimeoutException("MQTT broker did not respond to PINGREQ.");
                await WriteAsync([0xc0, 0], _token);
            }
        }

        private async Task WriteAsync(byte[] frame, CancellationToken token)
        {
            await _writes.WaitAsync(token);
            try
            {
                await stream.WriteAsync(frame, token);
            }
            catch
            {
                _writeFailed = true;
                throw;
            }
            finally
            {
                _writes.Release();
            }
        }

        internal async Task<IReadOnlyList<string>> PublishAsync(string topic, string text, CancellationToken token)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_token, token);
            await _publishing.WaitAsync(deadline.Token);
            try
            {
                deadline.Token.ThrowIfCancellationRequested();
                ushort id = owner.NextId();
                byte[] frame = MqttPacket.Publish(id, topic, text, owner._qos);
                var pending = owner._qos == 0 ? null : new Pending(id);
                Volatile.Write(ref _pending, pending);
                deadline.CancelAfter(TimeSpan.FromSeconds(3));
                await WriteAsync(frame, deadline.Token);
                if (pending != null) await pending.Receipt.Task.WaitAsync(deadline.Token);
                // As with the upstream client, QoS 0 has a local send ID only.
                return [id.ToString(CultureInfo.InvariantCulture)];
            }
            catch (OperationCanceledException) when (_token.IsCancellationRequested && !token.IsCancellationRequested)
            {
                throw new IOException("MQTT disconnected. Delivery status is unknown.");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                await lifetime.CancelAsync();
                throw new TimeoutException("MQTT confirmation timed out. Delivery status is unknown.");
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
                // A cancelled write can leave a partial packet. Never retry it on this or a new connection.
                await lifetime.CancelAsync();
                throw;
            }
            finally
            {
                Volatile.Write(ref _pending, null);
                _publishing.Release();
            }
        }
    }
}
