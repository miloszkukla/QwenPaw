using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using QwenPaw.Core;
using Xunit;
using static QwenPaw.ModelChecks.Tests.ProbeFixture;

namespace QwenPaw.ModelChecks.Tests;

public sealed class ModelCheckerTests
{
    [Fact]
    public async Task ManagedTextOnlyRouteCannotPassTheImageCheckByGuessing()
    {
        var fixture = new ProbeFixture();
        var report = await fixture.Check(provider: Model with { Id = "qwenpaw-local" });
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(ModelProbe.Image));
        Assert.DoesNotContain(fixture.Requests, request => Kind(request) == ModelProbe.Image);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Structured));
        Assert.Null(Assert.Single(report.Results, r => r.Probe == ModelProbe.Image).Usage);
    }

    [Fact]
    public async Task ConstructionAndReadsArePassiveAndTheDefaultIsOneTextTurn()
    {
        var fixture = new ProbeFixture();
        var checker = new ModelChecker(fixture);
        Assert.Empty(fixture.Requests);
        var report = await checker.CheckAsync(Model);
        Assert.Equal(ModelProbe.Text, Kind(Assert.Single(fixture.Requests)));
        Assert.True(report.Matches(Model));
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal("live", report.Availability.Verification);
        Assert.False(report.Availability.Retryable);
        Assert.Null(report.Availability.HttpStatus);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Text));
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Tools));
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Image));
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Structured));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task FullPassUsesIsolatedSyntheticInputsOnlyAndReportsTimingsAndUsage()
    {
        var fixture = new ProbeFixture();
        var profile = Model with
        {
            KeyVariable = "SYNTHETIC_KEY_NAME", Temperature = 0.4, TopP = 0.8, TopK = 7, Seed = 123,
            FrequencyPenalty = 0.1, PresencePenalty = 0.3, Stop = [Sensitive]
        };
        var report = await fixture.Check(provider: profile, agentId: "owner");
        ModelProbe[] order = [ModelProbe.Text, ModelProbe.Tools, ModelProbe.Image, ModelProbe.Structured];
        Assert.Equal(order, fixture.Requests.Select(Kind));
        Assert.Equal(order, report.Results.Select(r => r.Probe));
        Assert.Equal(fixture.Observations, report.Results);
        Assert.All(fixture.Requests, request =>
        {
            Assert.Equal("owner", request.AgentId);
            Assert.Null(request.Fallback);
            Assert.Null(request.RefreshContext);
            Assert.Equal(Kind(request) == ModelProbe.Tools ? 2 : 1, request.MaxSteps);
            Assert.Equal(profile with
            {
                MaxTokens = 256, Temperature = null, TopP = null, TopK = null, Seed = null,
                FrequencyPenalty = null, PresencePenalty = null, Stop = null
            }, request.Provider);
            var prompt = Assert.Single(request.History);
            Assert.Equal(Role.User, prompt.Role);
            Assert.DoesNotContain(Sensitive, prompt.Text);
            Assert.Null(prompt.ToolCalls);
            if (Kind(request) != ModelProbe.Image) Assert.Null(prompt.Attachments);
            if (Kind(request) != ModelProbe.Tools) Assert.Empty(request.Tools);
        });
        Assert.Equal("qwenpaw_probe", Assert.Single(fixture.Requests[1].Tools).Name);
        Assert.Equal(3, fixture.Completed);
        Assert.All(report.Results, result =>
        {
            Assert.Equal(CapabilityStatus.Supported, result.Status);
            Assert.Equal(new TokenUsage(5, 3, 2), result.Usage);
            Assert.Equal(40, result.FirstOutputMilliseconds);
            Assert.Equal(result.Probe == ModelProbe.Tools ? 40 : 45, result.ElapsedMilliseconds);
        });
        Assert.Equal(175, report.ElapsedMilliseconds);
        Assert.Equal(FakeClock.Start.AddMilliseconds(45), report.Availability.CheckedAt);
        Assert.Equal(FakeClock.Start.AddMilliseconds(175), report.CheckedAt);
        Assert.Equal(new TokenUsage(20, 12, 8), report.Usage);
        Assert.Equal(Sensitive, Assert.Single(profile.Stop!));
        string json = JsonSerializer.Serialize(report);
        foreach (var value in new[] { Sensitive, profile.KeyVariable!, profile.Name, profile.Model, profile.BaseUrl,
                     "PAW_42", "probe.png", "owner", "qwenpaw_probe" })
            Assert.DoesNotContain(value, json);
    }

    [Theory]
    [InlineData(ModelProbe.Tools)]
    [InlineData(ModelProbe.Image)]
    [InlineData(ModelProbe.Structured)]
    [InlineData(ModelProbe.Tools | ModelProbe.Image)]
    public async Task SelectiveChecksAlwaysRunTextFirstAndNoUnrequestedCalls(ModelProbe selected)
    {
        var fixture = new ProbeFixture();
        var report = await fixture.Check(selected, Model with { MaxTokens = 42 });
        var expected = new[] { ModelProbe.Text, ModelProbe.Tools, ModelProbe.Image, ModelProbe.Structured }
            .Where(p => p == ModelProbe.Text || selected.HasFlag(p)).ToArray();
        Assert.Equal(expected, fixture.Requests.Select(Kind));
        Assert.Equal(expected, report.Results.Select(r => r.Probe));
        Assert.All(fixture.Requests, item => Assert.Equal(42, item.Provider.MaxTokens));
    }

    [Fact]
    public async Task ImageFixtureIsTheActualUpstream32By32RedPngAndPromptDoesNotGiveTheAnswerAway()
    {
        var fixture = new ProbeFixture();
        await fixture.Check(ModelProbe.Image);
        var prompt = Assert.Single(fixture.Requests.Last().History);
        var image = Assert.Single(prompt.Attachments!);
        Assert.Equal("image/png", image.MediaType);
        Assert.DoesNotContain("red", prompt.Text + image.Name, StringComparison.OrdinalIgnoreCase);
        var bytes = Convert.FromBase64String(image.DataBase64);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);
        Assert.Equal(32, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)));
        Assert.Equal(32, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
        Assert.Equal(8, bytes[24]);
        Assert.Equal(2, bytes[25]);
        int size = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(33));
        Assert.Equal("IDAT"u8.ToArray(), bytes[37..41]);
        using var idat = new MemoryStream(bytes, 41, size);
        using var inflate = new ZLibStream(idat, CompressionMode.Decompress);
        byte[] scanline = new byte[97];
        for (int row = 0; row < 32; row++)
        {
            inflate.ReadExactly(scanline);
            Assert.Equal(0, scanline[0]);
            for (int x = 1; x < scanline.Length; x += 3)
                Assert.Equal(new byte[] { 255, 0, 0 }, scanline[x..(x + 3)]);
        }
        Assert.Equal(-1, inflate.ReadByte());
    }

    [Fact]
    public async Task ReportsSurviveJsonRoundTripAndCannotBeReusedAcrossModelsEndpointsOrAccounts()
    {
        var fixture = new ProbeFixture();
        var profile = Model with { KeyVariable = "SYNTHETIC_A", Stop = ["END"] };
        var report = await fixture.Check(provider: profile, agentId: "main");
        var restored = JsonSerializer.Deserialize<ModelReport>(JsonSerializer.Serialize(report))!;
        Assert.Equal(report.Fingerprint, restored.Fingerprint);
        Assert.Equal(report.Availability, restored.Availability);
        Assert.Equal(report.Results.ToArray(), restored.Results.ToArray());
        Assert.True(restored.Matches(profile, "main"));
        Assert.True(restored.Matches(profile with { Name = "Renamed", Stop = ["END"] }, "main"));
        Assert.False(restored.Matches(profile));
        Assert.False(restored.Matches(profile, "different"));
        Assert.False((restored with { Results = null! }).Matches(profile, "main"));
        Assert.False((restored with { Results = [] }).Matches(profile, "main"));
        Assert.False((restored with { Availability = null! }).Matches(profile, "main"));
        foreach (var changed in new[]
        {
            profile with { Id = "other" }, profile with { Model = "other" }, profile with { Kind = ProviderKind.Responses },
            profile with { BaseUrl = "https://provider.invalid/v2" }, profile with { BaseUrl = "https://other.invalid/v1" },
            profile with { KeyVariable = "SYNTHETIC_B" }, profile with { Temperature = 0.5 }, profile with { ContextSize = 10000 },
            profile with { ReasoningEffort = "high" }, profile with { ServiceTier = "fast" }
        })
            Assert.False(restored.Matches(changed, "main"));
        profile.Stop![0] = "changed";
        Assert.False(restored.Matches(profile, "main"));
        Assert.Equal(4, fixture.Requests.Count);
    }

    [Fact]
    public async Task FingerprintIsCapturedBeforeAnyTransportAction()
    {
        var fixture = new ProbeFixture();
        var original = Model with { Stop = ["before"] };
        fixture.Reply = (probe, _, _) =>
        {
            original.Stop![0] = "after";
            return Task.FromResult(Success(probe));
        };
        var report = await fixture.Check(provider: original);
        Assert.False(report.Matches(original));
        Assert.True(report.Matches(original with { Stop = ["before"] }));
    }

    [Theory]
    [InlineData(0, 60)]
    [InlineData(-1, 60)]
    [InlineData(32, 60)]
    [InlineData(1, 0)]
    [InlineData(1, 601)]
    public async Task InvalidRequestsNeverReachTheModel(int flags, int seconds)
    {
        var fixture = new ProbeFixture();
        var checker = new ModelChecker(fixture);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => checker.CheckAsync(Model, (ModelProbe)flags, seconds));
        await Assert.ThrowsAsync<ArgumentException>(() => checker.CheckAsync(Model with { Model = "  " }));
        await Assert.ThrowsAsync<ArgumentException>(() => checker.CheckAsync(Model with { Id = "" }));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => checker.CheckAsync(Model with { Kind = (ProviderKind)42 }));
        Assert.Throws<ArgumentException>(() => new ModelChecker(fixture, " "));
        Assert.Throws<ArgumentNullException>(() => new ModelChecker(null!));
        Assert.Empty(fixture.Requests);
    }
}
