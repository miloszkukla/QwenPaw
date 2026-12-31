using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using System.Xml.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using QwenPaw.Channels;

namespace QwenPaw.Telephony.Tests;

internal sealed class TwilioFixture : IChannelHandler, IDisposable
{
    internal const string Public = "https://calls.example/edge%20alpha";
    internal const string Incoming = "/voice/incoming";
    internal const string Status = "/voice/status-callback";
    internal const string From = "+15550101";
    internal const string To = "+15550102";
    internal const string Sid = "CA-example";
    internal const string RawQuery = "?x=a%2Fb&x=two+three";

    internal readonly string AccountVariable = "QWEN_TEST_ACCOUNT_" + Guid.NewGuid().ToString("N");
    internal readonly string TokenVariable = "QWEN_TEST_TOKEN_" + Guid.NewGuid().ToString("N");
    internal readonly string Account = "AC" + Guid.NewGuid().ToString("N");
    internal readonly TelephonyAccess Access = new([From], [To, "+15550103"]);
    internal readonly TwilioVoiceChannel Voice;
    internal readonly CancellationTokenSource Stop = CancellationTokenSource.CreateLinkedTokenSource(
        TestContext.Current.CancellationToken);

    private readonly string _token = Guid.NewGuid().ToString("N");
    private readonly Channel<IncomingMessage> _messages = Channel.CreateUnbounded<IncomingMessage>();
    private readonly Clock _clock = new();

    internal TwilioFixture()
    {
        Stop.CancelAfter(TimeSpan.FromSeconds(8));
        Environment.SetEnvironmentVariable(AccountVariable, Account);
        Environment.SetEnvironmentVariable(TokenVariable, _token);
        Voice = new TwilioVoiceChannel(Access, new Uri(Public + "/"), 0, AccountVariable, TokenVariable, _clock);
    }

    private sealed class Clock : TimeProvider
    {
        internal long Now;
        public override long GetTimestamp() => Now;
    }

    internal void Expire() => _clock.Now += _clock.TimestampFrequency * 60;
    internal CancellationToken Token => Stop.Token;
    internal Func<IncomingMessage, CancellationToken, Task>? Callback { get; set; }
    internal ValueTask<IncomingMessage> NextAsync() => _messages.Reader.ReadAsync(Token);
    internal bool HasMessage => _messages.Reader.TryPeek(out _);

    public async Task HandleAsync(IncomingMessage message, CancellationToken ct)
    {
        if (Callback != null)
            await Callback(message, ct);
        await _messages.Writer.WriteAsync(message, ct);
    }

    private string Signature(string payload)
    {
        using var mac = new HMACSHA1(Encoding.UTF8.GetBytes(_token));
        return Convert.ToBase64String(mac.ComputeHash(Encoding.UTF8.GetBytes(payload)));
    }

    internal Dictionary<string, string> Fields() => new()
    {
        ["To"] = To,
        ["From"] = From,
        ["CallSid"] = Sid,
        ["AccountSid"] = Account
    };

    internal DefaultHttpContext Post(string path = Incoming, Dictionary<string, string>? form = null,
        string signedBase = Public, string signedQuery = RawQuery)
    {
        var context = new DefaultHttpContext();
        var request = context.Request;
        request.Path = path;
        request.Method = "POST";
        request.QueryString = new QueryString(RawQuery);
        request.Host = new HostString("untrusted.example");
        request.Headers["X-Forwarded-Host"] = "untrusted.example";
        request.Headers["X-Forwarded-Proto"] = "http";
        request.Headers["X-Qwenpaw-Ingress-Original-URL"] = $"https://untrusted.example{path}{RawQuery}";
        form ??= Fields();
        string material = signedBase + path + signedQuery +
            string.Concat(form.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => item.Key + item.Value));
        request.Headers["X-Twilio-Signature"] = Signature(material);
        request.ContentType = "application/x-www-form-urlencoded; charset=UTF-8";
        var body = string.Join("&", form.Select(item =>
            Uri.EscapeDataString(item.Key) + "=" + Uri.EscapeDataString(item.Value)));
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Response.Body = new MemoryStream();
        return context;
    }

    internal async Task<int> SubmitAsync(DefaultHttpContext context)
    {
        await Voice.ProcessAsync(context, this, Token);
        return context.Response.StatusCode;
    }

    internal async Task<Uri> IncomingAsync()
    {
        var context = Post();
        Assert.Equal(200, await SubmitAsync(context));
        Assert.StartsWith("application/xml", context.Response.ContentType);
        Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
        context.Response.Body.Position = 0;
        var relay = XDocument.Load(context.Response.Body).Root!.Element("Connect")!.Element("ConversationRelay")!;
        Assert.Equal("true", relay.Attribute("interruptible")!.Value);
        var uri = new Uri(relay.Attribute("url")!.Value);
        Assert.StartsWith("wss://calls.example/edge%20alpha/voice/ws?token=", uri.AbsoluteUri);
        return uri;
    }

    internal DefaultHttpContext Upgrade(Uri uri, TwilioSocket socket, string? signedUrl = null)
    {
        var context = new DefaultHttpContext();
        context.Features.Set<IHttpWebSocketFeature>(socket);
        context.Request.Method = "GET";
        context.Request.Path = "/voice/ws";
        context.Request.QueryString = new QueryString(uri.Query);
        context.Request.Headers["X-Twilio-Signature"] = Signature(signedUrl ?? uri.AbsoluteUri);
        return context;
    }

    public void Dispose()
    {
        Stop.Cancel();
        Voice.Dispose();
        Environment.SetEnvironmentVariable(AccountVariable, null);
        Environment.SetEnvironmentVariable(TokenVariable, null);
        Stop.Dispose();
    }
}

internal sealed class TwilioSocket : WebSocket, IHttpWebSocketFeature
{
    private readonly Channel<byte[]> _incoming = Channel.CreateUnbounded<byte[]>();
    private ReadOnlyMemory<byte> _frame;
    internal bool Accepted { get; private set; }
    internal bool Disposed { get; private set; }
    internal bool FailSend { get; set; }
    internal List<JsonElement> Sent { get; } = [];
    internal WebSocketCloseStatus? ClosedWith { get; private set; }

    public bool IsWebSocketRequest => true;
    public Task<WebSocket> AcceptAsync(WebSocketAcceptContext context)
    {
        Accepted = true;
        return Task.FromResult<WebSocket>(this);
    }

    internal void Push(object frame) => _incoming.Writer.TryWrite(JsonSerializer.SerializeToUtf8Bytes(frame));
    internal void PushRaw(byte[] raw) => _incoming.Writer.TryWrite(raw);
    internal void Setup() => Push(new
    {
        type = "setup", callSid = TwilioFixture.Sid, from = TwilioFixture.From, to = TwilioFixture.To
    });
    internal void Prompt(string text) => Push(new { type = "prompt", voicePrompt = text, last = true });
    internal void Disconnect() => _incoming.Writer.TryComplete();

    public override async Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        if (_frame.IsEmpty)
        {
            if (!await _incoming.Reader.WaitToReadAsync(cancellationToken))
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            _frame = await _incoming.Reader.ReadAsync(cancellationToken);
        }
        int size = Math.Min(47, Math.Min(_frame.Length, buffer.Count));
        _frame[..size].CopyTo(buffer.AsMemory());
        _frame = _frame[size..];
        return new WebSocketReceiveResult(size, WebSocketMessageType.Text, _frame.IsEmpty);
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type,
        bool endOfMessage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(WebSocketMessageType.Text, type);
        Assert.True(endOfMessage);
        if (FailSend)
            throw new IOException("Simulated interruption.");
        Sent.Add(JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan()));
        return Task.CompletedTask;
    }

    public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
    public override WebSocketCloseStatus? CloseStatus => ClosedWith;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override void Abort() => Disconnect();
    public override void Dispose()
    {
        Disposed = true;
        Disconnect();
    }

    public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken ct) =>
        CloseOutputAsync(status, description, ct);

    public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken ct)
    {
        ClosedWith = status;
        return Task.CompletedTask;
    }
}
