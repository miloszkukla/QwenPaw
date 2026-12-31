using System.Text;
using System.Text.Json;
using Xunit;

namespace QwenPaw.Mcp.Tests;

public sealed class ReadBoundaryTests
{
    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"topic\":5}")]
    [InlineData("{\"topic\":false}")]
    [InlineData("{\"topic\":{}}")]
    [InlineData("{\"topic\":\"first\",\"topic\":\"second\"}")]
    [InlineData("{\"Topic\":\"case mismatch\"}")]
    [InlineData("{\"topic\":\"first\",\"extra\":\"second\"}")]
    [InlineData("{\"topic\":\"first\",\"style\":null}")]
    public async Task UndeclaredMalformedAndMissingArgumentsNeverReachTheServer(string json)
    {
        var peer = new CatalogPeer();
        var policy = new CatalogPolicy();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        var prompt = (await connection.DiscoverPromptsAsync())[0];
        await Assert.ThrowsAsync<ArgumentException>(() => connection.GetPromptAsync(prompt, JsonElement.Parse(json)));
        Assert.DoesNotContain(policy.Requests, x => x.Operation == McpOperation.GetPrompt);
        Assert.DoesNotContain(peer.Requests, x => x.Method == "prompts/get");
    }

    [Fact]
    public async Task ArgumentBudgetCountsTheActualUtf8Snapshot()
    {
        var peer = new CatalogPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        var prompt = (await connection.DiscoverPromptsAsync())[0];
        var tooLarge = JsonElement.Parse("{\"topic\":\"" + new string('猫', 24000) + "\"}");
        await Assert.ThrowsAsync<ArgumentException>(() => connection.GetPromptAsync(prompt, tooLarge));
        Assert.DoesNotContain(peer.Requests, x => x.Method == "prompts/get");
    }

    [Fact]
    public async Task PromptApprovalOwnsTheExactArgumentSnapshot()
    {
        var peer = new CatalogPeer();
        var policy = new CatalogPolicy { Pause = McpOperation.GetPrompt };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, policy, () => peer);
        var prompt = (await connection.DiscoverPromptsAsync())[0];
        Task<McpPromptResult> pending;
        using (var document = JsonDocument.Parse("""{"topic":"selected text"}"""))
            pending = connection.GetPromptAsync(prompt, document.RootElement);
        await policy.Paused.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.DoesNotContain(peer.Requests, x => x.Method == "prompts/get");
        policy.Continue.SetResult(true);
        var result = await pending;
        Assert.Equal("selected text", result.Messages[0].Text);
        var approved = policy.Requests.Last().Arguments!.Value;
        Assert.True(JsonElement.DeepEquals(approved, peer.Requests.Last().Parameters.GetProperty("arguments")));
    }

    [Theory]
    [InlineData("mismatch")]
    [InlineData("excess-blocks")]
    [InlineData("multibyte")]
    [InlineData("aggregate")]
    [InlineData("binary")]
    [InlineData("binary-format")]
    [InlineData("invalid-mime")]
    public async Task InvalidResourcePayloadsNeverYieldPartialData(string issue)
    {
        var peer = new CatalogPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        var selected = (await connection.DiscoverResourcesAsync())[0];
        string uri = selected.Uri;
        object[] contents = issue switch
        {
            "mismatch" => [new { uri, text = "first" }, new { uri = CatalogPeer.SecondUri, text = "other" }],
            "excess-blocks" => Enumerable.Repeat<object>(new { uri, text = "data" }, 129).ToArray(),
            "multibyte" => [new { uri, text = new string('猫', 350000) }],
            "aggregate" => Enumerable.Repeat<object>(new { uri, text = new string('a', 530000) }, 2).ToArray(),
            "binary" => [new { uri, blob = Convert.ToBase64String(new byte[McpConnection.MaxContentBytes + 1]) }],
            "binary-format" => [new { uri, blob = "A%==" }],
            "invalid-mime" => [new { uri, mimeType = "text/plain\ninjected", text = "example" }],
            _ => throw new InvalidOperationException()
        };
        peer.Reply = (method, _) => method == "resources/read" ? new { contents } : null;
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.ReadResourceAsync(selected));
        Assert.Single(peer.Requests, x => x.Method == "resources/read");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AdvertisedSizeDoesNotPermitInvalidOrOversizedReads(bool negative)
    {
        var peer = new CatalogPeer
        {
            Reply = (method, _) => method == "resources/list"
                ? new { resources = new[] { new { uri = CatalogPeer.FirstUri, name = "entry", size = negative ? -1 : 1200000 } } }
                : null
        };
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        if (negative)
            await Assert.ThrowsAsync<InvalidDataException>(() => connection.DiscoverResourcesAsync());
        else
        {
            var selection = Assert.Single(await connection.DiscoverResourcesAsync());
            await Assert.ThrowsAsync<InvalidDataException>(() => connection.ReadResourceAsync(selection));
        }
        Assert.DoesNotContain(peer.Requests, x => x.Method == "resources/read");
    }

    [Theory]
    [InlineData("message-count")]
    [InlineData("image")]
    [InlineData("audio")]
    [InlineData("resource")]
    [InlineData("resource_link")]
    [InlineData("aggregate")]
    public async Task PromptBudgetCoversEverySupportedContentKind(string issue)
    {
        var peer = new CatalogPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        var selected = (await connection.DiscoverPromptsAsync())[1];
        object Message(object content) => new { role = "user", content };
        string uri = CatalogPeer.FirstUri;
        object[] messages = issue switch
        {
            "message-count" => Enumerable.Repeat(Message(new { type = "text", text = "a" }), 129).ToArray(),
            "image" or "audio" => [Message(new { type = issue, mimeType = "application/octet-stream", data = new string('A', 1500000) })],
            "resource" => [Message(new { type = issue, resource = new { uri, text = new string('x', 1100000) } })],
            "resource_link" => [Message(new { type = issue, uri = "relative", name = "other" })],
            "aggregate" => Enumerable.Repeat(Message(new { type = "text", text = new string('b', 500000) }), 3).ToArray(),
            _ => throw new InvalidOperationException()
        };
        peer.Reply = (method, _) => method == "prompts/get" ? new { messages } : null;
        await Assert.ThrowsAsync<InvalidDataException>(() => connection.GetPromptAsync(selected));
        Assert.DoesNotContain(peer.Requests, x => x.Method == "resources/read");
    }

    [Theory]
    [InlineData(9 * 1024 * 1024)]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task EnforcesHttpBodyLimitWithAndWithoutDeclaredLength(int advertisedBytes)
    {
        var peer = new CatalogPeer();
        await using var connection = await McpConnection.ConnectAsync(HttpPeer.Server, new CatalogPolicy(), () => peer);
        var selected = (await connection.DiscoverResourcesAsync())[0];
        var stream = new OversizedStream();
        var body = new StreamContent(stream);
        body.Headers.ContentType = new("application/json");
        if (advertisedBytes >= 0)
            body.Headers.ContentLength = advertisedBytes;
        peer.RawContent = method => method == "resources/read" ? body : null;
        var error = await Record.ExceptionAsync(() => connection.ReadResourceAsync(selected).WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.NotNull(error);
        Assert.IsNotType<TimeoutException>(error);
        Assert.Contains("8 MiB HTTP transport limit", error.ToString());
        Assert.Equal(advertisedBytes > 8 * 1024 * 1024 ? 0 : 8 * 1024 * 1024 + 1, stream.Bytes);
        Assert.True(stream.Disposed);
    }

    private sealed class OversizedStream : Stream
    {
        public int Bytes { get; private set; }
        public bool Disposed { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            count = Math.Min(9 * 1024 * 1024 - Bytes, count);
            buffer.AsSpan(offset, count).Fill((byte)' ');
            Bytes += count;
            return count;
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
