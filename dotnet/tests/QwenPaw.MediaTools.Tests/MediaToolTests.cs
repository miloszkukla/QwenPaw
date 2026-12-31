using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Documents;

namespace QwenPaw.MediaTools.Tests;

public sealed class MediaToolTests : MediaFixture
{
    [Fact]
    public async Task DiscoveryUsesUpstreamNamesSinglePathSchemasAndExplicitApprovals()
    {
        var tools = await new MediaToolService(Files, Deliver).BindToolsAsync(Chat, Ct);
        Assert.Equal([Image, Audio, Video, Send], tools.Select(t => t.Definition.Name));
        foreach (var binding in tools)
        {
            var tool = binding.Definition;
            Assert.True(tool.RequiresApproval);
            using var schema = JsonDocument.Parse(tool.Schema);
            Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean());
            string key = Assert.Single(schema.RootElement.GetProperty("required").EnumerateArray()).GetString()!;
            Assert.Equal(key, Assert.Single(schema.RootElement.GetProperty("properties").EnumerateObject()).Name);
            Assert.Equal(tool.Name == Send ? "file_path" : tool.Name[5..] + "_path", key);
            var review = binding.Review!(Call(tool.Name, "local/file.png"));
            Assert.False(review.Blocked);
            Assert.Contains(tool.Name == Send ? "local chat" : "model provider", review.Message);
        }
        var previews = await new MediaToolService(Files).BindToolsAsync(Chat, Ct);
        Assert.Equal([Image, Audio, Video], previews.Select(t => t.Definition.Name));
        Assert.Empty(Delivered);
        Assert.Empty(Root.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData(Image, "png", "image/png")]
    [InlineData(Image, "jpg", "image/jpeg")]
    [InlineData(Image, "gif", "image/gif")]
    [InlineData(Image, "webp", "image/webp")]
    [InlineData(Audio, "wav", "audio/wav")]
    [InlineData(Video, "mp4", "video/mp4")]
    public async Task ViewsReturnOneValidatedAttachmentWithBoundedMetadata(string tool, string extension, string mime)
    {
        var bytes = Fixture(extension);
        string name = "报告 sample." + extension.ToUpperInvariant();
        await Save("project/" + name, bytes);
        var result = await Invoke(tool, "project\\" + name);
        Assert.False(result.IsError, result.Text);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal("fixture-call", result.ToolCallId);
        Assert.Equal(tool, result.ToolName);
        var file = Assert.Single(result.Attachments!);
        Assert.Equal(name, file.Name);
        Assert.Equal(mime, file.MediaType);
        Assert.Equal(bytes, Convert.FromBase64String(file.DataBase64));
        using var json = JsonDocument.Parse(result.Text);
        var info = json.RootElement;
        Assert.True(info.GetProperty("untrusted").GetBoolean());
        Assert.Equal(bytes.Length, info.GetProperty("size_bytes").GetInt32());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), info.GetProperty("sha256").GetString());
        if (tool is Video or Image)
        {
            Assert.InRange(info.GetProperty("width").GetInt32(), 1, 8192);
            Assert.InRange(info.GetProperty("height").GetInt32(), 1, 8192);
        }
        if (tool is Audio or Video) Assert.True(info.GetProperty("duration_seconds").GetDouble() > 0);
        if (tool == Audio) Assert.Equal(1, info.GetProperty("channels").GetInt32());
        Assert.DoesNotContain(file.DataBase64, result.Text);
        Assert.DoesNotContain(Root.FullName, result.Text);
        Assert.Empty(Delivered);
        await Save("project/" + name, [0]);
        Assert.Equal(bytes, Convert.FromBase64String(file.DataBase64));
    }

    [Fact]
    public async Task LocalDeliveryFreezesTheFileAndNeverEchoesItToTheModel()
    {
        byte[] original = Encoding.UTF8.GetBytes("only the user gets this text");
        const string path = "notes/report.md";
        await Save(path, original);
        var service = new MediaToolService(Files, async (chat, file, token) =>
        {
            await Save(path, "a later version"u8.ToArray());
            await Deliver(chat, file, token);
        });
        var result = await Invoke(Send, path, service);
        Assert.False(result.IsError, result.Text);
        Assert.Null(result.Attachments);
        Assert.DoesNotContain("only the user", result.Text);
        Assert.DoesNotContain(Convert.ToBase64String(original), result.Text);
        var delivery = Assert.Single(Delivered);
        Assert.Same(Chat, delivery.Chat);
        Assert.Equal("report.md", delivery.File.Name);
        Assert.Equal("text/markdown", delivery.File.MediaType);
        Assert.Equal(original, Convert.FromBase64String(delivery.File.DataBase64));
        Assert.Equal("a later version", await Files.ReadTextAsync(path, Ct));
        var receipt = JsonElement.Parse(result.Text);
        Assert.True(receipt.GetProperty("delivered").GetBoolean());
        Assert.Equal(original.Length, receipt.GetProperty("size_bytes").GetInt32());
    }

    [Theory]
    [InlineData("docx")]
    [InlineData("xlsx")]
    [InlineData("pptx")]
    [InlineData("pdf")]
    public async Task DeliveryUsesNativeDocumentValidation(string extension)
    {
        string name = "notes." + extension;
        DocumentDraft draft = extension == "xlsx" ? new("Notes", Sheets: [new("Report", [["Day"], ["Friday"]])])
            : new("Notes", "Friday");
        byte[] bytes = await DocumentService.BuildAsync(name, draft, Ct);
        await Save(name, bytes);
        var result = await Invoke(Send, name);
        Assert.False(result.IsError, result.Text);
        var file = Assert.Single(Delivered).File;
        Assert.Equal(name, file.Name);
        Assert.Equal(bytes, Convert.FromBase64String(file.DataBase64));
        Assert.StartsWith("application/", file.MediaType);
        Assert.DoesNotContain("Friday", result.Text);
    }

    [Fact]
    public async Task DeliveryAndModelViewsHaveIndependentLimits()
    {
        var bytes = Fixture("png");
        await Save("diagram.png", bytes);
        var report = await Invoke(Send, "diagram.png");
        Assert.False(report.IsError, report.Text);
        Assert.Null(report.Attachments);
        Assert.Equal("image/png", Assert.Single(Delivered).File.MediaType);
        await Save("video.mp4", new byte[MediaToolService.MaxDeliveryBytes + 1]);
        Assert.True((await Invoke(Send, "video.mp4")).IsError);
        Assert.Single(Delivered);
    }

    [Fact]
    public async Task ExplicitAudioCallbackReceivesTheSnapshotAndReturnsOnlyUntrustedText()
    {
        var bytes = Fixture("wav");
        await Save("recording.wav", bytes);
        int count = 0;
        var service = new MediaToolService(Files, transcribe: (chat, attachment, token) =>
        {
            count++;
            token.ThrowIfCancellationRequested();
            Assert.Same(Chat, chat);
            Assert.Equal(bytes, Convert.FromBase64String(attachment.DataBase64));
            return Task.FromResult("Example transcript.");
        });
        var tool = await Tool(Audio, service);
        var call = Call(Audio, "recording.wav");
        var review = tool.Review!(call);
        Assert.Contains("transcription service", review.Message);
        Assert.Equal(0, count);
        var result = await tool.Execute(call, Ct);
        Assert.Equal(1, count);
        Assert.False(result.IsError, result.Text);
        Assert.Null(result.Attachments);
        var data = JsonElement.Parse(result.Text);
        Assert.True(data.GetProperty("untrusted").GetBoolean());
        Assert.Equal("Example transcript.", data.GetProperty("transcript").GetString());
        Assert.DoesNotContain(Convert.ToBase64String(bytes), result.Text);
    }
}
