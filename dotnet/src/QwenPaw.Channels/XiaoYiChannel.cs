using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace QwenPaw.Channels;

public enum XiaoYiOutcome { Completed, Failed, Canceled }

/// <summary>Huawei XiaoYi A2A. Allowlist the native session ID as both sender and conversation.</summary>
public sealed class XiaoYiChannel : ITextChannel
{
    private static readonly HttpMessageInvoker Handshake = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    });
    private static readonly int[] ReconnectSeconds = [1, 2, 5, 10, 30, 60];

    private readonly ChannelAccess _access;
    private readonly string _accessKey;
    private readonly string _secretKey;
    private readonly string _agent;
    private readonly Uri _endpoint;
    private readonly Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<WebSocket>> _connect;
    private readonly TimeSpan _heartbeat;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _events = new();
    private readonly HashSet<string> _accepted = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();
    private XiaoYiConnection? _connection;
    private int _running;
    private int _disposed;

    public XiaoYiChannel(ChannelAccess access, string accessKeyVariable = "XIAOYI_AK",
        string secretKeyVariable = "XIAOYI_SK", string agentIdVariable = "XIAOYI_AGENT_ID", Uri? endpoint = null)
        : this(access, accessKeyVariable, secretKeyVariable, agentIdVariable, endpoint, ConnectAsync,
            TimeSpan.FromSeconds(30)) { }

    internal XiaoYiChannel(ChannelAccess access, string accessKeyVariable, string secretKeyVariable,
        string agentIdVariable, Uri? endpoint,
        Func<Uri, IReadOnlyDictionary<string, string>, CancellationToken, Task<WebSocket>> connect,
        TimeSpan heartbeat)
    {
        ArgumentNullException.ThrowIfNull(access);
        _endpoint = endpoint ?? new Uri("wss://hag.cloud.huawei.com/openclaw/v1/ws/link");
        if (!_endpoint.IsAbsoluteUri || _endpoint.Scheme != "wss" || _endpoint.Host.Length == 0 ||
            _endpoint.UserInfo.Length != 0 || _endpoint.Query.Length != 0 || _endpoint.Fragment.Length != 0)
            throw new ArgumentException("Expected a secure XiaoYi WebSocket gateway.", nameof(endpoint));

        _access = access;
        _accessKey = ChannelTransport.Credential(accessKeyVariable);
        _secretKey = ChannelTransport.Credential(secretKeyVariable);
        _agent = ChannelTransport.Credential(agentIdVariable);
        _connect = connect;
        _heartbeat = heartbeat;
    }

    public string Name => "xiaoyi";
    public bool IsConnected => Volatile.Read(ref _connection) != null;

    private static async Task<WebSocket> ConnectAsync(Uri url, IReadOnlyDictionary<string, string> headers,
        CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            foreach (var (name, value) in headers)
                socket.Options.SetRequestHeader(name, value);
            // Managed ping/pong detection supplements the gateway's JSON heartbeat.
            socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
            socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            await socket.ConnectAsync(url, Handshake, token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task<WebSocket> OpenAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(_secretKey), Encoding.UTF8.GetBytes(timestamp));
        var headers = new Dictionary<string, string>
        {
            ["x-access-key"] = _accessKey,
            ["x-sign"] = Convert.ToBase64String(signature),
            ["x-ts"] = timestamp,
            ["x-agent-id"] = _agent
        };

        WebSocket? socket = null;
        try
        {
            socket = await _connect(_endpoint, headers, deadline.Token);
            var detail = new { agentId = _agent, hostname = Environment.MachineName };
            await ChannelTransport.SendAsync(socket, new
            {
                msgType = "clawd_bot_init", agentId = _agent, msgDetail = JsonSerializer.Serialize(detail)
            }, deadline.Token);
            return socket;
        }
        catch
        {
            socket?.Dispose();
            token.ThrowIfCancellationRequested();
            throw new WebSocketException("XiaoYi handshake or initialization failed.");
        }
    }

    public async Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(handler);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token, cancellationToken);
        var token = lifetime.Token;
        token.ThrowIfCancellationRequested();
        if (Interlocked.Exchange(ref _running, 1) != 0)
            throw new InvalidOperationException("The XiaoYi listener is already running.");

        try
        {
            int retries = 0;
            while (true)
            {
                WebSocket? socket = null;
                try
                {
                    socket = await OpenAsync(token);
                }
                catch (WebSocketException) when (retries < 50) { }

                if (socket != null)
                {
                    long start = Stopwatch.GetTimestamp();
                    using (socket)
                        await RunSocketAsync(socket, handler, token);
                    if (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(10))
                        retries = 0;
                }
                token.ThrowIfCancellationRequested();
                if (retries >= 50)
                    throw new WebSocketException("XiaoYi connection repeatedly closed.");
                int seconds = ReconnectSeconds[Math.Min(retries++, ReconnectSeconds.Length - 1)];
                await Task.Delay(TimeSpan.FromSeconds(seconds), token);
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private async Task RunSocketAsync(WebSocket socket, IChannelHandler handler, CancellationToken token)
    {
        using var session = CancellationTokenSource.CreateLinkedTokenSource(token);
        var connection = new XiaoYiConnection(socket, _agent, _heartbeat, Remember, session.Token);
        Volatile.Write(ref _connection, connection);
        var inbox = Channel.CreateBounded<XiaoYiRequest>(128);
        var dispatch = DispatchAsync(connection, handler, inbox.Reader, session.Token);
        var ping = connection.HeartbeatAsync();
        var reader = ReadAsync(socket, inbox.Writer, session.Token);
        try
        {
            var completed = await Task.WhenAny(reader, dispatch, ping);
            await completed;
        }
        finally
        {
            Volatile.Write(ref _connection, null);
            await session.CancelAsync();
            await Task.WhenAll(reader, dispatch, ping).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await connection.DrainAsync();
        }
    }

    private async Task ReadAsync(WebSocket socket, ChannelWriter<XiaoYiRequest> inbox, CancellationToken token)
    {
        while (true)
        {
            JsonElement? frame;
            try
            {
                frame = await ChannelTransport.ReadAsync(socket, token);
            }
            catch (JsonException)
            {
                continue;
            }
            catch (WebSocketException)
            {
                token.ThrowIfCancellationRequested();
                return;
            }
            if (frame == null)
                return;
            if (XiaoYiRequest.Read(frame.Value, _agent, _access) is { } request)
                await inbox.WriteAsync(request, token);
        }
    }

    private async Task DispatchAsync(XiaoYiConnection connection, IChannelHandler handler,
        ChannelReader<XiaoYiRequest> inbox, CancellationToken token)
    {
        await foreach (var item in inbox.ReadAllAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (item.Control != null)
            {
                await connection.ControlAsync(item);
                continue;
            }
            lock (_events)
            {
                if (_accepted.Contains(item.EventId!))
                    continue;
            }

            var target = await connection.BindAsync(item);
            var message = new IncomingMessage(Name, item.EventId!, item.Session, "xiaoyi:" + item.Session,
                target, item.Text!, false);
            await handler.HandleAsync(message, token);
            Remember(item.EventId!);
        }
    }

    private void Remember(string id)
    {
        lock (_events)
        {
            if (!_accepted.Add(id))
                return;
            _order.Enqueue(id);
            if (_order.Count > 4096)
                _accepted.Remove(_order.Dequeue());
        }
    }

    /// <summary>Write one complete answer and return the text artifact ID after both completion frames.</summary>
    public Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        return Connection(target, cancellationToken).FinishAsync(target, text, "completed", cancellationToken);
    }

    /// <summary>Close a task without an answer, e.g. after host cancellation. Use instead of SendAsync.</summary>
    public Task FinishAsync(ChannelTarget target, XiaoYiOutcome outcome, CancellationToken cancellationToken = default)
    {
        string state = outcome switch
        {
            XiaoYiOutcome.Completed => "completed",
            XiaoYiOutcome.Failed => "failed",
            XiaoYiOutcome.Canceled => "canceled",
            _ => throw new ArgumentOutOfRangeException(nameof(outcome))
        };
        return Connection(target, cancellationToken).FinishAsync(target, null, state, cancellationToken);
    }

    private XiaoYiConnection Connection(ChannelTarget target, CancellationToken token)
    {
        _access.Authorize(target);
        token.ThrowIfCancellationRequested();
        if (target.ThreadId == null)
            throw new ArgumentException("Use the original XiaoYi task target.", nameof(target));
        return Volatile.Read(ref _connection) ?? throw new InvalidOperationException("XiaoYi is disconnected.");
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try
        {
            _stop.Cancel();
        }
        finally
        {
            _stop.Dispose();
        }
    }
}
