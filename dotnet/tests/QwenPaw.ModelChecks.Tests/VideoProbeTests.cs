using System.Net;
using System.Text.Json;
using QwenPaw.Core;
using Xunit;
using static QwenPaw.ModelChecks.Tests.ProbeFixture;

namespace QwenPaw.ModelChecks.Tests;

public sealed class VideoProbeTests
{
    private static readonly ProviderProfile Gemini = Model with { Kind = ProviderKind.Gemini };

    [Fact]
    public async Task OriginalFourFlagsAndReportsRemainCompatibleAndVideoIsOptIn()
    {
        Assert.Equal(15, (int)ModelProbe.All);
        Assert.Equal(16, (int)ModelProbe.Video);
        var fixture = new ProbeFixture();
        var original = await fixture.Check((ModelProbe)15, Gemini);
        Assert.Equal(new[] { 1, 2, 4, 8 }, original.Results.Select(x => (int)x.Probe));
        Assert.DoesNotContain(fixture.Requests, r => Kind(r) == ModelProbe.Video);
        var loaded = JsonSerializer.Deserialize<ModelReport>(JsonSerializer.Serialize(original))!;
        Assert.True(loaded.Matches(Gemini));
        Assert.Equal(CapabilityStatus.Unknown, loaded.StatusOf(ModelProbe.Video));

        fixture = new ProbeFixture();
        var full = await fixture.Check(ModelProbe.All | ModelProbe.Video, Gemini);
        Assert.Equal(original.Fingerprint, full.Fingerprint);
        Assert.Equal(new[] { 1, 2, 4, 8, 16 }, fixture.Requests.Select(r => (int)Kind(r)));
        Assert.Equal(fixture.Observations, full.Results);
        Assert.Equal(new TokenUsage(25, 15, 10), full.Usage);
        Assert.Equal(220, full.ElapsedMilliseconds);
        Assert.Equal(45, full.Results[^1].ElapsedMilliseconds);
        Assert.Equal(40, full.Results[^1].FirstOutputMilliseconds);
        var saved = JsonSerializer.Serialize(full);
        Assert.DoesNotContain(Sensitive, saved);
        Assert.DoesNotContain("probe.mp4", saved);
        Assert.DoesNotContain("base64", saved);
        var restored = JsonSerializer.Deserialize<ModelReport>(saved)!;
        Assert.True(restored.Matches(Gemini));
        Assert.False(restored.Matches(Model));
        Assert.False((restored with { Results = [.. restored.Results, full.Results[^1]] }).Matches(Gemini));
        Assert.Equal(CapabilityStatus.Supported, restored.StatusOf(ModelProbe.Video));
        Assert.All(restored.Results, observation => Assert.Equal(CapabilityStatus.Supported, observation.Status));
    }

    [Fact]
    public async Task OnlyTheNativeMp4AdapterCanSendTheClipAndNoOtherInputsAreSupplied()
    {
        var fixture = new ProbeFixture();
        Assert.True(ModelChecker.CanSendVideo(Gemini));
        Assert.Empty(fixture.Requests);
        var report = await fixture.Check(ModelProbe.Video, Gemini, "owner");
        Assert.Equal(new[] { ModelProbe.Text, ModelProbe.Video }, fixture.Requests.Select(Kind));
        var request = fixture.Requests[1];
        Assert.Equal("owner", request.AgentId);
        Assert.Null(request.Fallback);
        Assert.Null(request.RefreshContext);
        Assert.Equal(1, request.MaxSteps);
        Assert.Empty(request.Tools);
        var prompt = Assert.Single(request.History);
        Assert.Equal(Role.User, prompt.Role);
        Assert.Null(prompt.ToolCalls);
        var file = Assert.Single(prompt.Attachments!);
        Assert.Equal("video/mp4", file.MediaType);
        Assert.Equal("probe.mp4", file.Name);
        Assert.DoesNotContain("blue", prompt.Text + file.Name, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("http", prompt.Text, StringComparison.OrdinalIgnoreCase);
        Assert.True(report.Matches(Gemini, "owner"));
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Image));
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Video));
    }

    [Fact]
    public async Task IncompatibleAdaptersNeverSendAPlaceholderOrAllowAGuessToEstablishSupport()
    {
        ProviderProfile[] profiles =
        [
            Model, Model with { Kind = ProviderKind.Responses }, Model with { Kind = ProviderKind.Anthropic },
            Model with { Kind = ProviderKind.Ollama }, Model with { Kind = ProviderKind.Ollama, BaseUrl = "https://provider.invalid/api" },
            Model with { Kind = ProviderKind.Codex }, Gemini with { Id = "qwenpaw-local" },
            Gemini with { BaseUrl = "local://gguf/example" }
        ];
        foreach (var profile in profiles)
        {
            Assert.False(ModelChecker.CanSendVideo(profile));
            var fixture = new ProbeFixture { Reply = (_, _, _) => Task.FromResult(new[] { Count(), Answer("blue") }) };
            var report = await fixture.Check(ModelProbe.Video, profile);
            Assert.Equal(ModelProbe.Text, Kind(Assert.Single(fixture.Requests)));
            Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
            Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(ModelProbe.Video));
            var unavailable = report.Results[1];
            Assert.Equal(fixture.Observations, report.Results);
            Assert.Contains("No video request", unavailable.Message);
            Assert.Equal(0, unavailable.ElapsedMilliseconds);
            Assert.Null(unavailable.FirstOutputMilliseconds);
            Assert.Null(unavailable.Usage);
            Assert.Equal(new TokenUsage(5, 3, 2), report.Usage);
        }
    }

    [Theory]
    [InlineData("blue", true)]
    [InlineData(" BLUE.\n", true)]
    [InlineData("navy", true)]
    [InlineData("azure", true)]
    [InlineData("cobalt", true)]
    [InlineData("cyan", true)]
    [InlineData("indigo", true)]
    [InlineData("蓝", true)]
    [InlineData("蓝色。", true)]
    [InlineData("藍色", true)]
    [InlineData("", false)]
    [InlineData("red", false)]
    [InlineData("not blue", false)]
    [InlineData("red or blue", false)]
    [InlineData("blueberry", false)]
    [InlineData("不是蓝色", false)]
    [InlineData("I cannot see any video.", false)]
    public async Task OnlyAnUnambiguousBlueFamilyAssistantAnswerPasses(string response, bool valid)
    {
        var fixture = new ProbeFixture
        {
            Reply = (probe, _, _) => Task.FromResult(probe == ModelProbe.Video
                ? [new(TurnEventKind.Reasoning, "blue"), new(TurnEventKind.Status, "blue"),
                    new(TurnEventKind.Text, "blue"), Answer(response)]
                : Success(probe))
        };
        var report = await fixture.Check(ModelProbe.Video, Gemini);
        Assert.Equal(valid ? CapabilityStatus.Supported : CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Video));
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Contains("video", report.Results[1].Message);
    }

    [Theory]
    [InlineData(ProviderKind.Gemini)]
    [InlineData(ProviderKind.Codex)]
    public async Task AFailedTextBaselineSkipsTheVideoCheckOnEveryRoute(ProviderKind kind)
    {
        var fixture = new ProbeFixture
        {
            Reply = (_, _, _) => throw new HttpRequestException(Sensitive, null, HttpStatusCode.Forbidden)
        };
        var report = await fixture.Check(ModelProbe.Video, Model with { Kind = kind });
        Assert.Equal(ModelProbe.Text, Kind(Assert.Single(fixture.Requests)));
        Assert.Equal(AvailabilityStatus.PermissionDenied, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Video));
        Assert.Contains("Skipped", report.Results[1].Message);
        Assert.Null(report.Results[1].Usage);
        Assert.Null(report.Results[1].HttpStatus);
        Assert.Null(report.Usage);
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
    }

    [Theory]
    [InlineData(400, "The model does not support video input.", true)]
    [InlineData(415, "Video input is not supported", true)]
    [InlineData(422, "不支持视频", true)]
    [InlineData(400, "The model does not support video.", true)]
    [InlineData(422, "Unsupported video format", false)]
    [InlineData(415, "Unsupported video input format", false)]
    [InlineData(422, "不支持视频编码", false)]
    [InlineData(400, "The model does not support images", false)]
    [InlineData(400, "Invalid media encoding", false)]
    [InlineData(403, "Video is not supported", false)]
    [InlineData(429, "Video is not supported", false)]
    [InlineData(503, "Video is not supported", false)]
    public async Task OnlyAnExplicitCapabilityRejectionDisprovesVideo(int code, string detail, bool unsupported)
    {
        var fixture = new ProbeFixture
        {
            Reply = (probe, _, _) => probe == ModelProbe.Video
                ? throw new HttpRequestException(Sensitive + " " + detail, null, (HttpStatusCode)code)
                : Task.FromResult(Success(probe))
        };
        var report = await fixture.Check(ModelProbe.Video, Gemini);
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(unsupported ? CapabilityStatus.Unsupported : CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Video));
        Assert.Equal(code, report.Results[1].HttpStatus);
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
    }

    [Theory]
    [InlineData(400, 3, CapabilityStatus.Supported)]
    [InlineData(429, 2, CapabilityStatus.Unknown)]
    public async Task AnInconclusiveImageLeavesVideoIndependentButARateLimitStopsFurtherRequests(
        int code, int calls, CapabilityStatus expected)
    {
        var fixture = new ProbeFixture
        {
            Reply = (probe, _, _) => probe == ModelProbe.Image
                ? throw new HttpRequestException(Sensitive, null, (HttpStatusCode)code)
                : Task.FromResult(Success(probe))
        };
        var report = await fixture.Check(ModelProbe.Image | ModelProbe.Video, Gemini);
        Assert.Equal(calls, fixture.Requests.Count);
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Image));
        Assert.Equal(expected, report.StatusOf(ModelProbe.Video));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VideoHonorsCallerCancellationAndItsOwnTimeoutWithoutPublishingALateResult(bool cancel)
    {
        var fixture = new ProbeFixture();
        using var lifetime = new CancellationTokenSource();
        var hung = new TaskCompletionSource<TurnEvent[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken observed = default;
        fixture.Reply = (probe, _, token) =>
        {
            if (probe != ModelProbe.Video) return Task.FromResult(Success(probe));
            observed = token;
            return hung.Task;
        };
        var pending = fixture.Check(ModelProbe.Video, Gemini, token: lifetime.Token);
        Assert.True(observed.CanBeCanceled);
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Equal(ModelProbe.Text, Assert.Single(fixture.Observations).Probe);
        if (cancel)
        {
            lifetime.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Single(fixture.Observations);
        }
        else
        {
            fixture.Time.Advance(60000);
            var report = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
            Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Video));
            Assert.Equal(60000, report.Results[1].ElapsedMilliseconds);
            Assert.Contains("timed out", report.Results[1].Message);
            Assert.Equal(new TokenUsage(5, 3, 2), report.Usage);
        }
        Assert.True(observed.IsCancellationRequested);
        int notifications = fixture.Observations.Count;
        hung.SetResult(Success(ModelProbe.Video));
        Assert.Equal(notifications, fixture.Observations.Count);
    }
}
