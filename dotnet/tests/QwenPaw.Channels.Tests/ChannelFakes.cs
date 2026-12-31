using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Channels.Tests;

internal sealed class BotEnvironment : IDisposable
{
    internal string BotVariable { get; } = $"QWENPAW_TEST_BOT_{Guid.NewGuid():N}";
    internal string AppVariable { get; } = $"QWENPAW_TEST_APP_{Guid.NewGuid():N}";
    internal string Bot { get; } = Guid.NewGuid().ToString("N");
    internal string App { get; } = Guid.NewGuid().ToString("N");

    internal BotEnvironment()
    {
        Environment.SetEnvironmentVariable(BotVariable, Bot);
        Environment.SetEnvironmentVariable(AppVariable, App);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(BotVariable, null);
        Environment.SetEnvironmentVariable(AppVariable, null);
    }
}

internal sealed record Request(Uri Url, string? Authorization, JsonElement Body, HttpMethod Method);

internal sealed class FakeHttp(Func<Request, object> respond) : HttpMessageHandler
{
    public List<Request> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        if (request.RequestUri?.Host is "api.telegram.org" or "slack.com")
            Assert.Equal(HttpMethod.Post, request.Method);
        JsonElement body = request.Content?.Headers.ContentType?.MediaType == "application/json"
            ? await request.Content.ReadFromJsonAsync<JsonElement>(cancellationToken) : default;
        var received = new Request(request.RequestUri!, request.Headers.Authorization?.ToString(), body, request.Method);
        Requests.Add(received);
        object response = respond(received);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
    }
}

internal sealed class Receiver(Func<IncomingMessage, CancellationToken, Task>? receive = null) : IChannelHandler
{
    public List<IncomingMessage> Received { get; } = [];

    public Task HandleAsync(IncomingMessage message, CancellationToken cancellationToken)
    {
        Received.Add(message);
        return receive?.Invoke(message, cancellationToken) ?? Task.CompletedTask;
    }
}

internal sealed class FakeSocket(CancellationTokenSource stop, params object[] frames) : WebSocket
{
    private readonly Queue<byte[]> _frames = new(frames.Select(frame => JsonSerializer.SerializeToUtf8Bytes(frame)));
    private int _offset;
    public List<string> Acknowledged { get; } = [];
    public List<JsonElement> Sent { get; } = [];
    public bool Disposed { get; private set; }

    public override Task<WebSocketReceiveResult> ReceiveAsync(
        ArraySegment<byte> buffer, CancellationToken cancellationToken)
    {
        if (_frames.Count == 0)
            stop.Cancel();
        cancellationToken.ThrowIfCancellationRequested();

        byte[] frame = _frames.Peek();
        // Force fragmentation, including across multi-byte UTF-8 characters.
        int count = Math.Min(7, frame.Length - _offset);
        frame.AsSpan(_offset, count).CopyTo(buffer.AsSpan());
        _offset += count;
        bool end = _offset == frame.Length;
        if (end)
        {
            _frames.Dequeue();
            _offset = 0;
        }
        return Task.FromResult(new WebSocketReceiveResult(count, WebSocketMessageType.Text, end));
    }

    public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType,
        bool endOfMessage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Assert.Equal(WebSocketMessageType.Text, messageType);
        Assert.True(endOfMessage);
        using var ack = JsonDocument.Parse(Encoding.UTF8.GetString(buffer));
        Sent.Add(ack.RootElement.Clone());
        if (ack.RootElement.TryGetProperty("envelope_id", out var id))
            Acknowledged.Add(id.GetString()!);
        return Task.CompletedTask;
    }

    public override WebSocketState State => Disposed ? WebSocketState.Closed : WebSocketState.Open;
    public override WebSocketCloseStatus? CloseStatus => null;
    public override string? CloseStatusDescription => null;
    public override string? SubProtocol => null;
    public override void Abort() => Dispose();
    public override void Dispose() => Disposed = true;

    public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken) => Task.CompletedTask;

    public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription,
        CancellationToken cancellationToken) => Task.CompletedTask;
}
