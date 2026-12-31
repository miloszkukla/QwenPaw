using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Channels;

/// <summary>MQTT 3.1.1 over TLS, or plain TCP on loopback. Restrict publish topics with broker ACLs.</summary>
public sealed partial class MqttChannel : ITextChannel
{
    private const string Placeholder = "{client_id}";
    private readonly ChannelAccess _access;
    private readonly Uri _broker;
    private readonly string _subscribe, _publish;
    private readonly string[] _filter;
    private readonly int _qos;
    private readonly bool _clean, _allowRedirect;
    private readonly string? _username, _password;
    private readonly string _clientId = $"mqtt-{Guid.NewGuid():N}";
    private readonly HashSet<ushort> _accepted = [];
    private readonly CancellationTokenSource _stop = new();
    private Connection? _active;
    private ushort _cursor;
    private int _running, _disposed;

    public MqttChannel(ChannelAccess access, Uri broker, string subscribeTopic, string publishTopic,
        int qos = 2, string? usernameVariable = null, string? passwordVariable = null,
        bool cleanSession = true, bool allowRedirect = false)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(broker);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscribeTopic);
        ArgumentException.ThrowIfNullOrWhiteSpace(publishTopic);
        if (!broker.IsAbsoluteUri || broker.Host.Length == 0 || broker.UserInfo.Length != 0 ||
            broker.AbsolutePath is not ("" or "/") || broker.Query.Length != 0 || broker.Fragment.Length != 0 ||
            broker.Port == 0 || !(broker.Scheme == "mqtts" || broker.Scheme == "mqtt" &&
                IPAddress.TryParse(broker.IdnHost, out var address) && IPAddress.IsLoopback(address)))
            throw new ArgumentException("Expected mqtts://host[:port] or mqtt://loopback-ip[:port].", nameof(broker));
        if (qos is < 0 or > 2)
            throw new ArgumentOutOfRangeException(nameof(qos));
        if ((usernameVariable == null) != (passwordVariable == null))
            throw new ArgumentException("Supply both MQTT credential variable names or neither.");

        _filter = subscribeTopic.Split('/');
        if (InvalidTopic(subscribeTopic) || _filter.Any(part => part != "+" && part.Contains('+')) ||
            _filter.Take(_filter.Length - 1).Any(part => part.Contains('#')) ||
            _filter[^1].Contains('#') && _filter[^1] != "#")
            throw new ArgumentException("Invalid MQTT topic filter.", nameof(subscribeTopic));
        var levels = publishTopic.Split('/');
        if (InvalidTopic(publishTopic) || publishTopic.IndexOfAny(['+', '#']) >= 0 ||
            levels.Count(part => part == Placeholder) != 1 ||
            levels.Any(part => part != Placeholder && part.IndexOfAny(['{', '}']) >= 0))
            throw new ArgumentException("Use one {client_id} topic level without wildcards.", nameof(publishTopic));

        _broker = broker;
        _access = access;
        _subscribe = subscribeTopic;
        _publish = publishTopic;
        _qos = qos;
        _clean = cleanSession;
        _allowRedirect = allowRedirect;
        if (usernameVariable != null)
        {
            _username = ChannelTransport.Credential(usernameVariable);
            _password = ChannelTransport.Credential(passwordVariable!);
        }
    }

    public string Name => "mqtt";

    private static bool InvalidTopic(string topic) =>
        topic.StartsWith('$') || topic.Any(char.IsControl) || MqttPacket.Utf8.GetByteCount(topic) > ushort.MaxValue;

    private static bool ValidId(string id) =>
        id.Length > 0 && id == id.Trim() && id is not ("." or "..") && id.IndexOfAny(['/', '+', '#', '{', '}']) < 0 &&
        !InvalidTopic(id);

    private bool Matches(string[] levels)
    {
        for (int i = 0; i < _filter.Length; i++)
        {
            if (_filter[i] == "#") return true;
            if (i >= levels.Length || _filter[i] != "+" && levels[i] != _filter[i]) return false;
        }
        return levels.Length == _filter.Length;
    }

    private string? Destination(string id)
    {
        if (!ValidId(id)) return null;
        string topic = _publish.Replace(Placeholder, id, StringComparison.Ordinal);
        return InvalidTopic(topic) || Matches(topic.Split('/')) ? null : topic;
    }

    private IncomingMessage? Parse(string topic, ReadOnlySpan<byte> payload)
    {
        if (InvalidTopic(topic) || topic.IndexOfAny(['+', '#']) >= 0) return null;
        var levels = topic.Split('/');
        if (levels.Length < 2 || !Matches(levels)) return null;
        string source = levels[1];
        if (!ValidId(source) || !_access.Accepts(source, source)) return null;
        string target = source;
        string? text;
        try
        {
            text = MqttPacket.Utf8.GetString(payload).Trim();
            try
            {
                using var document = JsonDocument.Parse(text);
                var value = document.RootElement;
                text = value.Text("text");
                var redirect = value.Field("redirect_client_id");
                if (redirect.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
                {
                    if (redirect.ValueKind != JsonValueKind.String) return null;
                    if (redirect.GetString() is { Length: > 0 } id && id != source)
                    {
                        if (!_allowRedirect || !_access.Accepts(id, id)) return null;
                        target = id;
                    }
                }
            }
            catch (JsonException)
            {
                // Non-JSON payloads are ordinary UTF-8 text.
            }
            if (string.IsNullOrWhiteSpace(text) || Destination(target) == null) return null;
        }
        catch (Exception ex) when (ex is DecoderFallbackException or EncoderFallbackException or InvalidOperationException)
        {
            return null;
        }
        return new(Name, $"mqtt:{Guid.NewGuid():N}", source, $"mqtt:{source}", new(target), text, false);
    }

    public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
        RunCoreAsync(handler, OpenAsync, cancellationToken);

    internal Task RunStreamAsync(Stream stream, IChannelHandler handler, CancellationToken token) =>
        RunCoreAsync(handler, _ => Task.FromResult(stream), token);

    private async Task<Stream> OpenAsync(CancellationToken token)
    {
        var client = new TcpClient();
        bool secure = _broker.Scheme == "mqtts";
        try
        {
            int port = _broker.Port > 0 ? _broker.Port : secure ? 8883 : 1883;
            await client.ConnectAsync(_broker.IdnHost, port, token);
            var network = client.GetStream();
            if (!secure) return network;
            var tls = new SslStream(network);
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = _broker.IdnHost
                }, token);
                return tls;
            }
            catch
            {
                tls.Dispose();
                throw;
            }
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private ushort NextId() => _cursor = _cursor == ushort.MaxValue ? (ushort)1 : (ushort)(_cursor + 1);

    private async Task RunCoreAsync(IChannelHandler handler, Func<CancellationToken, Task<Stream>> open,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(handler);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, token);
        lifetime.Token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("MQTT is already receiving.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            using var stream = await open(timeout.Token);
            var connection = new Connection(this, stream, lifetime);
            await connection.SubscribeAsync(timeout.Token);
            Volatile.Write(ref _active, connection);
            try
            {
                await connection.RunAsync(handler);
            }
            finally
            {
                Volatile.Write(ref _active, null);
                await connection.StopAsync();
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    public Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        _access.Authorize(target);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (target.ThreadId != null || Destination(target.ConversationId) is not { } topic)
            throw new ArgumentException("Invalid or self-subscribed MQTT destination.", nameof(target));
        var active = Volatile.Read(ref _active) ?? throw new InvalidOperationException("MQTT is not subscribed.");
        return active.PublishAsync(topic, text, cancellationToken);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { _stop.Cancel(); }
        finally { _stop.Dispose(); }
    }
}
