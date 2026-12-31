using System.Text.Json;
using static QwenPaw.Creative.Tests.Fixture;
using static QwenPaw.Creative.CreativeProvider;

namespace QwenPaw.Creative.Tests;

public sealed class WanTests
{
    private static readonly ImageReference Image = ImageReference.FromUrl("https://images.example.test/input");

    [Fact]
    public async Task PaidTextRequestIsSubmittedOnceAndPolledOnlyOnTheSelectedRegionalService()
    {
        using var wire = new Fixture();
        wire.Json("""{"output":{"task_id":"job-1","task_status":"PENDING","status_url":"https://other.example.test/job"}}""");
        wire.Job("RUNNING");
        wire.Job("SUCCEEDED", url: Url);
        wire.Media(Movie("vide", "soun"), "video/mp4");
        var client = wire.Client(Wan27, "https://regional.example.test/api/v1/");
        var asset = await client.TextToVideoAsync(new("prompt", "1080P", "3:4", 15, "exclude", Url, false));
        var submit = wire.Api[0];
        Assert.Equal(HttpMethod.Post, submit.Method);
        Assert.Equal("https://regional.example.test/api/v1/services/aigc/video-generation/video-synthesis", submit.Url);
        Assert.Equal("enable", submit.AsyncMode);
        Assert.Equal("wan2.7-t2v-2026-04-25", submit.Body.GetProperty("model").GetString());
        var input = submit.Body.GetProperty("input");
        Assert.Equal("prompt", input.GetProperty("prompt").GetString());
        Assert.Equal("exclude", input.GetProperty("negative_prompt").GetString());
        Assert.Equal(Url, input.GetProperty("audio_url").GetString());
        var parameters = submit.Body.GetProperty("parameters");
        Assert.Equal("1080P", parameters.GetProperty("resolution").GetString());
        Assert.Equal("3:4", parameters.GetProperty("ratio").GetString());
        Assert.Equal(15, parameters.GetProperty("duration").GetInt32());
        Assert.False(parameters.GetProperty("prompt_extend").GetBoolean());
        Assert.Equal(3, wire.Api.Count);
        Assert.All(wire.Api, request => Assert.Equal("Bearer " + Key, request.Auth));
        Assert.All(wire.Api.Skip(1), request =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://regional.example.test/api/v1/tasks/job-1", request.Url);
            Assert.Null(request.AsyncMode);
            Assert.Equal(JsonValueKind.Undefined, request.Body.ValueKind);
        });
        Assert.Equal(2, wire.Waits.Count);
        Assert.Equal(Variable, Assert.Single(wire.Credentials));
        var download = Assert.Single(wire.Downloads);
        Assert.Equal(Url, download.Url);
        Assert.Null(download.Auth);
        Assert.Null(download.AsyncMode);
        Assert.Equal("video/mp4", asset.MediaType);
        Assert.Matches(@"^wan27_[a-f0-9]{32}\.mp4$", asset.Name);
        Assert.Equal(Movie("vide", "soun"), asset.Data);
    }

    [Theory]
    [InlineData("first", "first_frame")]
    [InlineData("last", "first_frame,last_frame")]
    [InlineData("audio", "first_frame,driving_audio")]
    [InlineData("clip", "first_clip")]
    public async Task ImageModesSendTheDedicatedMediaRolesWithoutARatio(string mode, string expected)
    {
        using var wire = new Fixture();
        wire.Video();
        var request = new WanFrameRequest("prompt", mode == "clip" ? null : ImageReference.FromBytes(Png),
            mode == "last" ? Image : null, mode == "audio" ? Url : null, mode == "clip" ? Url : null);
        await wire.Client(Wan27).ImageToVideoAsync(request);
        var body = wire.Api[0].Body;
        Assert.Equal("wan2.7-i2v-2026-04-25", body.GetProperty("model").GetString());
        var media = body.GetProperty("input").GetProperty("media");
        Assert.Equal(expected, string.Join(",", media.EnumerateArray().Select(i => i.GetProperty("type").GetString())));
        if (mode != "clip")
            Assert.Equal("data:image/png;base64," + Convert.ToBase64String(Png), media[0].GetProperty("url").GetString());
        if (mode is "audio" or "clip")
            Assert.Equal(Url, media[media.GetArrayLength() - 1].GetProperty("url").GetString());
        var parameters = body.GetProperty("parameters");
        Assert.Equal(5, parameters.GetProperty("duration").GetInt32());
        Assert.Equal("720P", parameters.GetProperty("resolution").GetString());
        Assert.True(parameters.GetProperty("prompt_extend").GetBoolean());
        Assert.False(parameters.TryGetProperty("ratio", out _));
    }

    [Fact]
    public async Task ReferencesRemainOrderedByImagesVideosThenFirstFrame()
    {
        using var wire = new Fixture();
        wire.Video();
        await wire.Client(Wan27).ReferenceToVideoAsync(new("prompt", [Image, ImageReference.FromBytes(Webp)],
            [Url, "https://cdn.example.test/video2"], ImageReference.FromBytes(Jpeg), Ratio: "1:1", Duration: 2));
        var body = wire.Api[0].Body;
        Assert.Equal("wan2.7-r2v", body.GetProperty("model").GetString());
        var media = body.GetProperty("input").GetProperty("media");
        Assert.Equal(["reference_image", "reference_image", "reference_video", "reference_video", "first_frame"],
            media.EnumerateArray().Select(m => m.GetProperty("type").GetString()));
        Assert.Equal(Url, media[2].GetProperty("url").GetString());
        Assert.StartsWith("data:image/jpeg;base64,", media[4].GetProperty("url").GetString());
        Assert.Equal("1:1", body.GetProperty("parameters").GetProperty("ratio").GetString());
    }

    [Fact]
    public void IncompatibleAndMissingReferenceCombinationsFailBeforeDispatch()
    {
        using var wire = new Fixture();
        var client = wire.Client(Wan27);
        foreach (var request in new WanFrameRequest[]
        {
            new("prompt"), new("prompt", LastFrame: Image), new("prompt", Image, Image, Url),
            new("prompt", Image, FirstClipUrl: Url), new("prompt", FirstClipUrl: "file:///tmp/clip"),
            new("prompt", Image, DrivingAudioUrl: "http://127.0.0.1/a")
        })
            Assert.Throws<ArgumentException>(() => { _ = client.ImageToVideoAsync(request); });
        foreach (var request in new WanReferenceRequest[]
        {
            new("prompt", []), new("prompt", [], [Url]), new("prompt", [Image], ["private-file.mp4"]),
            new("prompt", [Image, Image, Image, Image, Image], [Url]),
            new("prompt", [Image, Image, Image, Image, Image, Image])
        })
            Assert.Throws<ArgumentException>(() => { _ = client.ReferenceToVideoAsync(request); });
        Assert.Empty(wire.Credentials);
        Assert.Empty(wire.Api);
    }

    [Fact]
    public void InvalidTimingShapeOrPromptNeverSubmits()
    {
        using var wire = new Fixture();
        var client = wire.Client(Wan27);
        foreach (var request in new WanTextRequest[]
        {
            new(""), new(" "), new("prompt\0hidden"), new(new string('t', 5001)),
            new("text", "480P"), new("text", Ratio: "21:9"), new("text", Duration: 1), new("text", Duration: 16),
            new("text", NegativePrompt: new string('n', 501)), new("text", AudioUrl: "file:///tmp/audio")
        })
            Assert.ThrowsAny<ArgumentException>(() => { _ = client.TextToVideoAsync(request); });
        Assert.Throws<InvalidOperationException>(() => { _ = client.GenerateAsync(new("prompt")); });
        Assert.Throws<InvalidOperationException>(() => { _ = wire.Client(GptImage2).TextToVideoAsync(new("prompt")); });
        Assert.Empty(wire.Api);
        Assert.Empty(wire.Credentials);
    }

    [Theory]
    [InlineData("FAILED")]
    [InlineData("CANCELED")]
    [InlineData("UNKNOWN")]
    [InlineData("Unexpected")]
    public async Task TerminalErrorsNeverStartAnotherJobOrFollowAnErrorUrl(string status)
    {
        using var wire = new Fixture();
        wire.Job("PENDING");
        wire.Job(status, url: Url);
        var error = await Assert.ThrowsAsync<CreativeException>(() => wire.Client(Wan27).TextToVideoAsync(new("private")));
        Assert.DoesNotContain("private", error.ToString());
        Assert.Equal([HttpMethod.Post, HttpMethod.Get], wire.Api.Select(r => r.Method));
        Assert.Empty(wire.Downloads);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cmd?q")]
    [InlineData("../tasks")]
    [InlineData("foo%2Fbar")]
    [InlineData("https://other.test/task")]
    [InlineData("id\r\nheader")]
    public async Task InvalidTaskIdentifiersCannotChangeThePollAddress(string id)
    {
        using var wire = new Fixture();
        wire.Job("PENDING", id);
        await Assert.ThrowsAsync<CreativeException>(() => wire.Client(Wan27).TextToVideoAsync(new("request")));
        Assert.Single(wire.Api);
        Assert.Empty(wire.Waits);
        Assert.Empty(wire.Downloads);
    }

    [Fact]
    public async Task MismatchedTaskIdentityDiscardsTheResultBeforeDownloading()
    {
        using var wire = new Fixture();
        wire.Job("RUNNING");
        wire.Job("SUCCEEDED", "another-job", Url);
        await Assert.ThrowsAsync<CreativeException>(() => wire.Client(Wan27).ImageToVideoAsync(new("x", Image)));
        Assert.Equal(2, wire.Api.Count);
        Assert.Empty(wire.Downloads);
    }
}
