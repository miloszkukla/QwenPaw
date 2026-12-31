using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using QwenPaw.Creative;
using QwenPaw.Creator;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private const string Pixel =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    private sealed class OfflineRender : HttpMessageHandler
    {
        public int Submissions;
        public JsonElement Payload;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
        {
            Interlocked.Increment(ref Submissions);
            Assert.Equal(HttpMethod.Post, message.Method);
            Assert.Equal("https://api.openai.com/v1/images/generations", message.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer synthetic", message.Headers.Authorization?.ToString());
            Payload = JsonSerializer.Deserialize<JsonElement>(await message.Content!.ReadAsStringAsync(token));
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new[] { new { b64_json = Pixel } } }) };
        }
    }

    [Fact]
    public async Task CreatorPreviewRequiresMatchingReviewAndOneSubmissionWithoutSharingWithChat()
    {
        var wire = new OfflineRender();
        using var offline = new HttpClient(wire);
        int reads = 0;
        var transport = new CreativeTransport(offline, offline, variable =>
        {
            Assert.Equal("DEMO_IMAGE_KEY", variable);
            reads++;
            return "synthetic";
        }, Task.Delay);
        await using var host = new PawHost(_root.FullName, _loop) { CreativeClientFactory = o => new(o, transport) };
        var service = host.Creator("default");
        var project = await service.CreateAsync("Garden", "Test project", cancellationToken: Token);
        var request = new CreationRequest(new(CreativeProvider.GptImage2, "DEMO_IMAGE_KEY"), CreationMode.Image, "Preview only");
        var plan = await host.PrepareCreationAsync("default", project.Id, request, [], Token);
        var other = await host.PrepareCreationAsync("default", project.Id, request with { Quality = "high" }, [], Token);
        Assert.NotEqual(plan.Sha256, other.Sha256);
        Assert.Equal("gpt-image-2", plan.Review.Model);
        Assert.Equal(request.Prompt, plan.Review.Request.Prompt);
        Assert.Empty(plan.Review.Inputs);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await plan.SubmitAsync(other.Sha256, Token));
        Assert.Equal(0, reads);
        Assert.Equal(0, wire.Submissions);
        var asset = Assert.Single(await plan.SubmitAsync(plan.Sha256, Token));
        Assert.Equal(request.Prompt, wire.Payload.GetProperty("prompt").GetString());
        var saved = await service.GetAsync(project.Id, Token);
        Assert.Equal(asset, Assert.Single(saved.Assets));
        Assert.Empty(saved.SelectedAssetIds);
        Assert.Equal(project.Version, saved.Version);
        Assert.Equal(Convert.FromBase64String(Pixel), await service.ReadAssetAsync(project.Id, asset.Id, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await plan.SubmitAsync(plan.Sha256, Token));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await other.SubmitAsync(other.Sha256, Token));
        Assert.Equal(1, wire.Submissions);
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(CreativeProvider.GptImage2, false, "/images/generations")]
    [InlineData(CreativeProvider.GptImage2, true, "/images/edits")]
    [InlineData(CreativeProvider.QwenImage, false, "/multimodal-generation/generation")]
    [InlineData(CreativeProvider.QwenImage, true, "/multimodal-generation/generation")]
    public async Task CreatorReferencesAreSelectedExplicitlyFromTheCurrentProject(CreativeProvider provider, bool edit, string path)
    {
        var service = _host.Creator("default");
        var p = await service.CreateAsync("Source", "Reference selection", cancellationToken: Token);
        p = await service.AddAssetAsync(p.Id, "reference.png", Convert.FromBase64String(Pixel), Token);
        var source = p.Assets.Single();
        var request = new CreationRequest(new(provider, "TEST_KEY"), CreationMode.Image, "Preview only");
        string[] selected = edit ? [source.Id] : [];
        var plan = await _host.PrepareCreationAsync("default", p.Id, request, selected, Token);
        Assert.EndsWith(path, plan.Review.Endpoint.AbsolutePath);
        Assert.Equal(selected, plan.Review.Inputs.Select(asset => asset.Id));
        if (edit) Assert.Equal(source.Sha256, plan.Review.Inputs.Single().Sha256);
        var other = await service.CreateAsync("Other", "Keep separate", cancellationToken: Token);
        await Assert.ThrowsAsync<ArgumentException>(() => _host.PrepareCreationAsync("default", other.Id, request, [source.Id], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.PrepareCreationAsync("default", p.Id, request, [source.Id, source.Id], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.PrepareCreationAsync("default", p.Id,
            request with { Connection = new(provider, "QWENPAW_OAUTH_KEY") }, [], Token));
    }

    [Theory]
    [InlineData(CreationMode.TextVideo, false, "wan2.7-t2v-2026-04-25")]
    [InlineData(CreationMode.FrameVideo, true, "wan2.7-i2v-2026-04-25")]
    [InlineData(CreationMode.ReferenceVideo, true, "wan2.7-r2v")]
    public async Task CreatorReviewsTheSelectedSilentVideoRequest(CreationMode mode, bool reference, string model)
    {
        var service = _host.Creator("default");
        var p = await service.CreateAsync("Preview", "Only preview", cancellationToken: Token);
        p = await service.AddAssetAsync(p.Id, "ref.png", Convert.FromBase64String(Pixel), Token);
        // Only check the host validation and review. A prepared operation never launches this executable.
        var request = new CreationRequest(new(CreativeProvider.Wan27, "TEST_KEY", Ffmpeg: Environment.ProcessPath), mode, "Preview");
        string[] selected = reference ? [p.Assets.Single().Id] : [];
        var plan = await _host.PrepareCreationAsync("default", p.Id, request, selected, Token);
        Assert.Equal(model, plan.Review.Model);
        Assert.True(plan.Review.Request.Connection.Silent);
        Assert.Equal(selected, plan.Review.Inputs.Select(v => v.Id));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.PrepareCreationAsync("default", p.Id,
            request with { Connection = request.Connection with { Silent = false } }, selected, Token));
    }

    [Fact]
    public async Task MultipleGeneratedAssetsAreImportedTogetherAndNeverAutoSelected()
    {
        var service = _host.Creator("default");
        var project = await service.CreateAsync("Preview", "Test validation", cancellationToken: Token);
        var png = ("test.png", "image/png", Convert.FromBase64String(Pixel));
        var invalid = ("bad.png", "image/png", new byte[] { 1, 2, 3 });
        await Assert.ThrowsAsync<ArgumentException>(() => service.AddGeneratedAsync(project.Id, [png, invalid], Token));
        Assert.Empty((await service.GetAsync(project.Id, Token)).Assets);
        var items = await service.AddGeneratedAsync(project.Id, [png, png], Token);
        Assert.Equal(2, items.Count);
        Assert.Equal(items[0].Id, items[1].Id);
        var saved = await service.GetAsync(project.Id, Token);
        Assert.Empty(saved.SelectedAssetIds);
        Assert.Single(saved.Assets);
    }
}
