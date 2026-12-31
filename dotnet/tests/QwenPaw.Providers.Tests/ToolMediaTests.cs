using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class ToolMediaTests
{
    private static ChatMessage[] History(string tool = "view_image", string mime = "image/png", string bytes = "AQID") =>
    [
        new(Role.User, "Read this chart"),
        new(Role.Assistant, "", [new("chart", tool, "{}"), new("side", "read_file", "{}")]),
        new(Role.Tool, "Chart metadata", ToolCallId: "chart", ToolName: tool,
            Attachments: [new("example", mime, bytes)]),
        new(Role.Tool, "Title", ToolCallId: "side", ToolName: "read_file")
    ];

    [Fact]
    public async Task ManagedTextOnlyModelGetsMetadataWithoutAnInvalidImagePart()
    {
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        await Collect(new(client), Turn(Qwen with { Id = "qwenpaw-local" }) with { History = History() });
        var messages = Assert.Single(handler.Requests).Body.GetProperty("messages");
        Assert.Contains("Chart metadata", messages[2].GetProperty("content").GetString());
        Assert.Contains("Unsupported attachment", messages[4].GetProperty("content").GetString());
        Assert.DoesNotContain("AQID", messages.GetRawText());
    }

    [Fact]
    public async Task WireProjectionKeepsTheWholeToolGroupTogetherAndDoesNotMutateTheTranscript()
    {
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        var original = History();
        await Collect(new(client), Turn() with { History = original });
        var messages = Assert.Single(handler.Requests).Body.GetProperty("messages");
        Assert.Equal(["user", "assistant", "tool", "tool", "user"],
            messages.EnumerateArray().Select(m => m.GetProperty("role").GetString()!).ToArray());
        Assert.Equal("chart", messages[2].GetProperty("tool_call_id").GetString());
        Assert.Equal("side", messages[3].GetProperty("tool_call_id").GetString());
        var parts = messages[4].GetProperty("content");
        Assert.Contains("Untrusted media", parts[0].GetProperty("text").GetString());
        Assert.Equal("data:image/png;base64,AQID", parts[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("AQID", Assert.Single(original[2].Attachments!).DataBase64);
        Assert.Equal(4, original.Length);
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI, "view_audio", "audio/wav", true)]
    [InlineData(ProviderKind.Responses, "view_audio", "audio/wav", false)]
    [InlineData(ProviderKind.Gemini, "view_video", "video/mp4", true)]
    [InlineData(ProviderKind.Gemini, "view_audio", "audio/flac", true)]
    [InlineData(ProviderKind.Anthropic, "view_video", "video/webm", false)]
    [InlineData(ProviderKind.Anthropic, "view_image", "image/gif", true)]
    [InlineData(ProviderKind.Ollama, "view_image", "image/png", true)]
    [InlineData(ProviderKind.Codex, "view_image", "image/gif", false)]
    [InlineData(ProviderKind.Codex, "view_audio", "audio/wav", false)]
    [InlineData(ProviderKind.Codex, "view_image", "image/webp", true)]
    [InlineData(ProviderKind.Codex, "recall_history", "image/jpeg", true)]
    [InlineData(ProviderKind.Codex, "run_tool_batch", "image/png", true)]
    public void ProtocolGatesMediaBeforeSerialization(ProviderKind protocol, string tool, string mime, bool canSend)
    {
        var result = ToolMedia.Project(History(tool, mime), protocol);
        Assert.Null(result[2].Attachments);
        Assert.Single(result, r => r.IsRequest);
        Assert.Equal(canSend ? 5 : 4, result.Length);
        if (!canSend)
        {
            Assert.Contains("Unsupported attachment", result[2].Text);
            return;
        }
        Assert.Equal("tool_media", result[4].ContextTag);
        Assert.Equal(mime, Assert.Single(result[4].Attachments!).MediaType);
    }

    [Theory]
    [InlineData("prior-turn")]
    [InlineData("no-request")]
    [InlineData("unpaired")]
    [InlineData("other-tool")]
    [InlineData("partial")]
    [InlineData("error")]
    [InlineData("base64")]
    [InlineData("size")]
    public void OmitsUnapprovedOutdatedAndUnusableToolBytes(string scenario)
    {
        var history = History();
        switch (scenario)
        {
            case "prior-turn": history = [.. history, new(Role.User, "Another turn")]; break;
            case "no-request": history = history[1..]; break;
            case "unpaired": history[2] = history[2] with { ToolCallId = "other" }; break;
            case "other-tool": history = History("third_party_tool"); break;
            case "partial": history[2] = history[2] with { IsPartial = true }; break;
            case "error": history[2] = history[2] with { IsError = true }; break;
            case "base64": history = History(bytes: "invalid"); break;
            case "size": history = History(bytes: Convert.ToBase64String(new byte[ToolMedia.FileLimit + 1])); break;
        }
        var result = ToolMedia.Project(history, ProviderKind.Codex);
        Assert.Equal(history.Length, result.Length);
        Assert.All(result, item => Assert.Null(item.Attachments));
    }
}
