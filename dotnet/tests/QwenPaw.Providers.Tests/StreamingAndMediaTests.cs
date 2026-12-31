using System.IO.Pipelines;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class StreamingAndMediaTests
{
    [Fact]
    public async Task YieldsUtf8AcrossSplitReadsAndCancelsBeforeTheConnectionCloses()
    {
        var pipe = new Pipe();
        var content = new StreamContent(pipe.Reader.AsStream());
        content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
        var handler = new ScriptedHandler(new HttpResponseMessage { Content = content });
        using var client = new HttpClient(handler);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loop = new AgentLoop(client);
        await using var stream = loop.RunAsync(Turn(), Result, stop.Token).GetAsyncEnumerator();
        try
        {
            var pending = stream.MoveNextAsync().AsTask();
            var bytes = Encoding.UTF8.GetBytes(":ping\r\n\r\ndata: {\"choices\":[{\"delta\":\r\ndata: {\"content\":\"é🐾\"}}]}\r\n\r\n");
            foreach (var b in bytes)
                await pipe.Writer.WriteAsync(new byte[] { b }, stop.Token);
            Assert.True(await pending);
            Assert.Equal(new TurnEvent(TurnEventKind.Text, "é🐾"), stream.Current);
            var next = stream.MoveNextAsync().AsTask();
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
            Assert.Single(handler.Requests);
        }
        finally
        {
            await pipe.Writer.CompleteAsync();
        }
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI, """{"choices":[{"message":{"content":"Ready."}}]}""")]
    [InlineData(ProviderKind.Responses, """{"status":"completed","output":[{"type":"message","content":[{"type":"output_text","text":"Ready."}]}]}""")]
    [InlineData(ProviderKind.Anthropic, """{"type":"message","content":[{"type":"text","text":"Ready."}]}""")]
    [InlineData(ProviderKind.Gemini, """[{"candidates":[{"content":{"parts":[{"text":"Ready."}]},"finishReason":"STOP"}]}]""")]
    [InlineData(ProviderKind.Ollama, """{"message":{"content":"Ready."},"done":true}""")]
    public async Task UsesEachProtocolsImageFormatAndAcceptsCompleteJsonResponses(ProviderKind kind, string reply)
    {
        var handler = new ScriptedHandler(Json(reply));
        using var client = new HttpClient(handler);
        var profile = Qwen with { Kind = kind, BaseUrl = "https://example.test" };
        var file = new Attachment("test.png", "image/png", "AQID");
        var request = new TurnRequest(profile, [new(Role.User, "Describe", Attachments: [file])], []);
        var events = await Collect(new(client), request);
        Assert.Equal("Ready.", events[^1].Message!.Text);
        var body = Assert.Single(handler.Requests).Body;
        var binary = kind switch
        {
            ProviderKind.OpenAI => body.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("image_url").GetProperty("url"),
            ProviderKind.Responses => body.GetProperty("input")[0].GetProperty("content")[1].GetProperty("image_url"),
            ProviderKind.Anthropic => body.GetProperty("messages")[0].GetProperty("content")[1].GetProperty("source").GetProperty("data"),
            ProviderKind.Gemini => body.GetProperty("contents")[0].GetProperty("parts")[1].GetProperty("inlineData").GetProperty("data"),
            ProviderKind.Ollama => body.GetProperty("messages")[0].GetProperty("images")[0],
            _ => throw new InvalidOperationException()
        };
        Assert.Equal(kind is ProviderKind.OpenAI or ProviderKind.Responses ? "data:image/png;base64,AQID" : "AQID", binary.GetString());
    }

    [Fact]
    public async Task OversizedOrUnsupportedMediaUsesPlaceholdersWithoutMutatingSavedHistory()
    {
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        var bytes = Convert.ToBase64String(new byte[2 * 1024 * 1024 + 1]);
        var message = new ChatMessage(Role.User, "Read", Attachments:
        [
            new("big.png", "image/png", bytes),
            new("invalid.png", "image/png", "?"),
            new("notes.md", "text/markdown", Convert.ToBase64String(Encoding.UTF8.GetBytes("My note."))),
            new("binary", "application/octet-stream", "AQID")
        ]);
        var request = Turn() with { History = [message] };
        await Collect(new(client), request);
        var content = Assert.Single(handler.Requests).Body.GetProperty("messages")[0].GetProperty("content").GetString();
        Assert.Contains("big.png", content);
        Assert.Contains("invalid.png", content);
        Assert.Contains("My note.", content);
        Assert.Contains("Unsupported attachment: binary", content);
        Assert.True(content!.Length < 500);
        Assert.Equal(bytes, message.Attachments![0].DataBase64);
        Assert.Equal("Read", message.Text);
    }

    [Fact]
    public async Task OpenAICompatibleOllamaUsesV1Transport()
    {
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        var profile = Qwen with { Kind = ProviderKind.Ollama, BaseUrl = "http://localhost:11434/v1/" };
        var events = await Collect(new(client), Turn(profile));
        Assert.Equal("All done.", events[^1].Message!.Text);
        Assert.Equal("/v1/chat/completions", Assert.Single(handler.Requests).Uri.AbsolutePath);
    }

    [Fact]
    public async Task PageAndCallRequestsCanShareTheSameClientWithoutHeaderCrosstalk()
    {
        var handler = new ScriptedHandler((index, _) => Task.FromResult(index == 0 ? Answer() : Json("""{"data":[]}""")));
        using var client = new HttpClient(handler);
        var loop = new AgentLoop(client);
        var variable = "QWENPAW_TEST_" + Guid.NewGuid().ToString("N");
        try
        {
            Environment.SetEnvironmentVariable(variable, "api-key");
            await Collect(loop, Turn(Qwen with { KeyVariable = variable }));
            await loop.ListModelsAsync(Qwen with { BaseUrl = "https://another.test/v1" });
            Assert.Equal("Bearer api-key", handler.Requests[0].Headers["Authorization"]);
            Assert.False(handler.Requests[1].Headers.ContainsKey("Authorization"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData("gpt-4o", "max_tokens")]
    [InlineData("gpt-5.1", "max_completion_tokens")]
    [InlineData("openai/o3", "max_completion_tokens")]
    [InlineData("qwen-plus", "max_tokens")]
    public async Task SelectsTheExpectedChatTokenField(string model, string name)
    {
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        await Collect(new(client), Turn(Qwen with { Model = model, MaxTokens = 777 }));
        var body = Assert.Single(handler.Requests).Body;
        Assert.Equal(777, body.GetProperty(name).GetInt32());
        Assert.False(body.TryGetProperty(name == "max_tokens" ? "max_completion_tokens" : "max_tokens", out _));
    }
}
