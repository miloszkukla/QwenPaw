using System.Text.Json;
using static QwenPaw.Creative.Tests.Fixture;
using static QwenPaw.Creative.CreativeProvider;

namespace QwenPaw.Creative.Tests;

public sealed class ImageTests
{
    [Theory]
    [InlineData(null, "1024x1024", "auto")]
    [InlineData("1024x1792", "1024x1792", "low")]
    [InlineData("1792x1024", "1792x1024", "high")]
    [InlineData("1024x1536", "1024x1536", "medium")]
    public async Task GptGenerationSendsExactlyOneExplicitJsonRequest(string? size, string expected, string quality)
    {
        using var wire = new Fixture();
        wire.Gpt();
        var client = wire.Client(GptImage2);
        Assert.Empty(wire.Credentials);
        var assets = await client.GenerateAsync(new("测试", size, Quality: quality));
        var request = Assert.Single(wire.Api);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.openai.com/v1/images/generations", request.Url);
        Assert.Equal("Bearer " + Key, request.Auth);
        Assert.Equal("application/json", request.MediaType);
        Assert.Null(request.AsyncMode);
        Assert.Equal(5, request.Body.EnumerateObject().Count());
        Assert.Equal("gpt-image-2", request.Body.GetProperty("model").GetString());
        Assert.Equal("测试", request.Body.GetProperty("prompt").GetString());
        Assert.Equal(expected, request.Body.GetProperty("size").GetString());
        Assert.Equal(quality, request.Body.GetProperty("quality").GetString());
        Assert.Equal(1, request.Body.GetProperty("n").GetInt32());
        Assert.DoesNotContain(Key, request.Body.GetRawText());
        var asset = Assert.Single(assets);
        Assert.Equal("image/png", asset.MediaType);
        Assert.Matches(@"^gpt_image2_[a-f0-9]{32}\.png$", asset.Name);
        Assert.Equal(Png, asset.Data);
        Assert.Empty(wire.Downloads);
    }

    [Fact]
    public async Task GptEditSnapshotsReferencesPreservesOrderAndOmitsUnsupportedFidelity()
    {
        using var wire = new Fixture();
        wire.Gpt();
        var client = wire.Client(GptImage2, "https://gateway.example.test/custom/images/edits");
        var copy = Png.ToArray();
        var image = ImageReference.FromBytes(copy);
        Array.Clear(copy);
        var asset = Assert.Single(await client.EditAsync(new("instruction", "auto"),
            [image, ImageReference.FromUrl(Url), ImageReference.FromBytes(Jpeg), ImageReference.FromBytes(Webp)]));
        var request = Assert.Single(wire.Api);
        Assert.Equal("https://gateway.example.test/custom/images/edits", request.Url);
        Assert.False(request.Body.TryGetProperty("input_fidelity", out _));
        var images = request.Body.GetProperty("images").EnumerateArray().Select(i => i.GetProperty("image_url").GetString());
        Assert.Equal(["data:image/png;base64," + Convert.ToBase64String(Png), Url,
            "data:image/jpeg;base64," + Convert.ToBase64String(Jpeg), "data:image/webp;base64," + Convert.ToBase64String(Webp)], images);
        Assert.StartsWith("gpt_image2_edit_", asset.Name);
        Assert.Empty(wire.Downloads);
        Assert.Throws<ArgumentException>(() => { _ = client.GenerateAsync(new("other")); });
    }

    [Fact]
    public async Task QwenGenerationUsesRegionalBaseAndDownloadsEveryChoiceWithoutProviderCredentials()
    {
        using var wire = new Fixture();
        const string second = "https://cdn.example.test/download";
        wire.Image(Url, second);
        wire.Media(Jpeg, "image/jpeg");
        wire.Media(Webp, "application/octet-stream");
        var client = wire.Client(QwenImage, "https://dashscope-intl.aliyuncs.com");
        var assets = await client.GenerateAsync(new("prompt", Count: 2, NegativePrompt: "omission", PromptExtend: false));
        var request = Assert.Single(wire.Api);
        Assert.Equal("https://dashscope-intl.aliyuncs.com/api/v1/services/aigc/multimodal-generation/generation", request.Url);
        Assert.Equal("Bearer " + Key, request.Auth);
        Assert.Null(request.AsyncMode);
        Assert.Equal("qwen-image-2.0-pro", request.Body.GetProperty("model").GetString());
        var message = Assert.Single(request.Body.GetProperty("input").GetProperty("messages").EnumerateArray());
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal("prompt", Assert.Single(message.GetProperty("content").EnumerateArray()).GetProperty("text").GetString());
        var parameters = request.Body.GetProperty("parameters");
        Assert.Equal(2, parameters.GetProperty("n").GetInt32());
        Assert.Equal("2048*2048", parameters.GetProperty("size").GetString());
        Assert.False(parameters.GetProperty("watermark").GetBoolean());
        Assert.False(parameters.GetProperty("prompt_extend").GetBoolean());
        Assert.Equal("omission", parameters.GetProperty("negative_prompt").GetString());
        Assert.Equal([Url, second], wire.Downloads.Select(x => x.Url));
        Assert.All(wire.Downloads, call =>
        {
            Assert.Null(call.Auth);
            Assert.Null(call.AsyncMode);
            Assert.Equal(HttpMethod.Get, call.Method);
            Assert.Equal(JsonValueKind.Undefined, call.Body.ValueKind);
        });
        Assert.Equal(["image/jpeg", "image/webp"], assets.Select(a => a.MediaType));
        Assert.Equal(Jpeg, assets[0].Data);
        Assert.Equal(Webp, assets[1].Data);
        Assert.EndsWith(".jpg", assets[0].Name);
        Assert.EndsWith(".webp", assets[1].Name);
        Assert.DoesNotContain("private", assets[0].Name);
    }

    [Theory]
    [InlineData("qwen-image-2.0-pro-2026-04-22")]
    [InlineData("qwen-image-2.0-2026-03-03")]
    [InlineData("qwen-image-edit-plus-2025-12-15")]
    [InlineData("qwen-image-edit-max-2026-01-16")]
    public async Task QwenEditsKeepReferencesBeforeTextAndAllowAutomaticSize(string model)
    {
        using var wire = new Fixture();
        wire.Image(Url);
        wire.Media(Png, "image/png");
        var client = wire.Client(QwenImage);
        await client.EditAsync(new("edit", Model: model), [ImageReference.FromUrl(Url), ImageReference.FromBytes(Webp)]);
        var body = Assert.Single(wire.Api).Body;
        Assert.Equal(model, body.GetProperty("model").GetString());
        var parameters = body.GetProperty("parameters");
        Assert.False(parameters.TryGetProperty("size", out _));
        Assert.False(parameters.TryGetProperty("negative_prompt", out _));
        Assert.True(parameters.GetProperty("prompt_extend").GetBoolean());
        var content = body.GetProperty("input").GetProperty("messages")[0].GetProperty("content");
        Assert.Equal(3, content.GetArrayLength());
        Assert.Equal(Url, content[0].GetProperty("image").GetString());
        Assert.StartsWith("data:image/webp;base64,", content[1].GetProperty("image").GetString());
        Assert.Equal("edit", content[2].GetProperty("text").GetString());
        Assert.Single(wire.Downloads);
    }

    [Fact]
    public async Task AsynchronousImageResponsesFollowTheSameApiRootAndUnwrapResults()
    {
        using var wire = new Fixture();
        wire.Job("PENDING");
        wire.Json(JsonSerializer.Serialize(new
        {
            output = new { task_status = "SUCCEEDED", task_id = "job-1", results = Choices(Url) }
        }));
        wire.Media(Png, "image/png");
        var client = wire.Client(QwenImage, "https://regional.example.test/api/v1" + CreativeOptions.Qwen);
        await client.GenerateAsync(new("text", Model: "qwen-image-max"));
        Assert.Equal("1328*1328", wire.Api[0].Body.GetProperty("parameters").GetProperty("size").GetString());
        Assert.Equal("https://regional.example.test/api/v1/tasks/job-1", wire.Api[1].Url);
        Assert.Equal(HttpMethod.Get, wire.Api[1].Method);
        Assert.Equal(TimeSpan.FromSeconds(5), Assert.Single(wire.Waits));
    }

    [Theory]
    [InlineData(GptImage2, 16)]
    [InlineData(QwenImage, 3)]
    public async Task EditReferenceCountsAreBoundedBeforeDispatch(CreativeProvider provider, int maximum)
    {
        using var wire = new Fixture();
        var client = wire.Client(provider);
        var request = new ImageRequest("test");
        var refs = Enumerable.Repeat(ImageReference.FromUrl(Url), maximum + 1).ToArray();
        Assert.Throws<ArgumentException>(() => { _ = client.EditAsync(request, []); });
        Assert.Throws<ArgumentException>(() => { _ = client.EditAsync(request, refs); });
        Assert.Throws<ArgumentException>(() => { _ = client.EditAsync(request, [null!]); });
        Assert.Empty(wire.Api);
        Assert.Empty(wire.Credentials);
        if (provider == GptImage2)
            wire.Gpt();
        else
        {
            wire.Image(Url);
            wire.Media(Png, "image/png");
        }
        Assert.Single(await client.EditAsync(request, refs[..maximum]));
    }

    [Theory]
    [InlineData(GptImage2, "bad-size", 1, null, null)]
    [InlineData(GptImage2, null, 2, null, null)]
    [InlineData(GptImage2, null, 1, "other", null)]
    [InlineData(GptImage2, null, 1, null, "qwen-image-2.0")]
    [InlineData(QwenImage, "3000*2048", 1, null, null)]
    [InlineData(QwenImage, "128*128", 1, null, null)]
    [InlineData(QwenImage, "2048x2048", 1, null, null)]
    [InlineData(QwenImage, "1*99999999", 1, null, null)]
    [InlineData(QwenImage, null, 7, null, null)]
    [InlineData(QwenImage, null, 0, null, null)]
    [InlineData(QwenImage, null, 1, "high", null)]
    [InlineData(QwenImage, null, 1, null, "qwen-image-edit-plus")]
    [InlineData(QwenImage, null, 2, null, "qwen-image-max")]
    [InlineData(QwenImage, null, 1, null, "qwen-image-unknown")]
    public void InvalidGenerationOptionsNeverResolveCredentials(CreativeProvider provider, string? size,
        int count, string? quality, string? model)
    {
        using var wire = new Fixture();
        var client = wire.Client(provider);
        Assert.Throws<ArgumentException>(() => { _ = client.GenerateAsync(new("x", size, count, quality, model)); });
        Assert.Empty(wire.Api);
        Assert.Empty(wire.Credentials);
    }

    [Fact]
    public void GenerationOnlyModelsDoNotProcessEditsAndReferencesCannotBePaths()
    {
        using var wire = new Fixture();
        var client = wire.Client(QwenImage);
        var image = ImageReference.FromBytes(Png);
        Assert.Throws<ArgumentException>(() => { _ = client.EditAsync(new("edit", Model: "qwen-image-plus"), [image]); });
        Assert.Throws<ArgumentException>(() => { _ = client.EditAsync(new("edit", Model: "qwen-image-edit"), [image, image]); });
        Assert.Throws<ArgumentException>(() => ImageReference.FromUrl("/media/photo.png"));
        Assert.Throws<ArgumentException>(() => ImageReference.FromUrl("file:///media/photo.png"));
        Assert.Throws<ArgumentException>(() => ImageReference.FromBytes("<svg/>"u8.ToArray()));
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageReference.FromBytes(Array.Empty<byte>()));
        Assert.Throws<ArgumentOutOfRangeException>(() => ImageReference.FromBytes(new byte[CreativeAsset.ImageLimit + 1]));
        Assert.Empty(wire.Api);
        Assert.Empty(wire.Credentials);
    }
}
