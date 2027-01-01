using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Providers;
using Xunit;
using static QwenPaw.ModelChecks.Tests.ProbeFixture;

namespace QwenPaw.ModelChecks.Tests;

public sealed class VideoWireTests
{
    // SHA-256 of upstream multimodal_prober.py _PROBE_VIDEO_B64 decoded to MP4. Verified offline
    // with FFprobe and FFmpeg as one silent 64 × 64 H.264 stream of ten solid blue frames.
    private const string ClipDigest = "29D4191AE02915A23DC4D5EBF466100DD143289ABAF2BA8DB8D176D256C05185";

    [Theory]
    [InlineData("blue", CapabilityStatus.Supported)]
    [InlineData("green", CapabilityStatus.Unknown)]
    [InlineData("OK", CapabilityStatus.Unknown)]
    public async Task GeminiSendsTheExactClipInlineAndRequiresVisibleEvidence(string answer, CapabilityStatus expected)
    {
        var fixture = new GeminiHandler(answer);
        using var http = new HttpClient(fixture);
        var profile = Model with { Kind = ProviderKind.Gemini };
        var report = await new ModelChecker(new AgentLoop(http)).CheckAsync(profile, ModelProbe.Video);
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(2, fixture.Requests.Count);
        Assert.Equal(expected, report.StatusOf(ModelProbe.Video));
        Assert.Equal(new TokenUsage(14, 6, 4), report.Usage);
        Assert.All(fixture.Requests, body =>
        {
            Assert.False(body.TryGetProperty("tools", out _));
            Assert.False(body.TryGetProperty("systemInstruction", out _));
            Assert.Equal(256, body.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
            Assert.Equal("user", Assert.Single(body.GetProperty("contents").EnumerateArray()).GetProperty("role").GetString());
        });
        var baseline = fixture.Requests[0].GetProperty("contents")[0].GetProperty("parts");
        Assert.True(Assert.Single(baseline.EnumerateArray()).TryGetProperty("text", out _));
        var parts = fixture.Requests[1].GetProperty("contents")[0].GetProperty("parts");
        Assert.Equal(2, parts.GetArrayLength());
        string prompt = parts[0].GetProperty("text").GetString()!;
        Assert.Contains("video", prompt);
        Assert.DoesNotContain("blue", prompt, StringComparison.OrdinalIgnoreCase);
        var data = Assert.Single(parts[1].EnumerateObject());
        Assert.Equal("inlineData", data.Name);
        Assert.Equal("video/mp4", data.Value.GetProperty("mimeType").GetString());
        byte[] binary = data.Value.GetProperty("data").GetBytesFromBase64();
        Assert.Equal(1837, binary.Length);
        Assert.Equal(ClipDigest, Convert.ToHexString(SHA256.HashData(binary)));
        Assert.DoesNotContain("fileData", parts.GetRawText());
        Assert.DoesNotContain("http", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.Value.GetProperty("data").GetString()!, JsonSerializer.Serialize(report));
    }

    [Theory]
    [InlineData(1, AvailabilityStatus.PermissionDenied)]
    [InlineData(2, AvailabilityStatus.Available)]
    public async Task SanitizedHttpErrorsRemainInconclusiveAndNeverReturnTheProviderBody(int failedTurn,
        AvailabilityStatus availability)
    {
        var fixture = new GeminiHandler("blue", failedTurn);
        using var http = new HttpClient(fixture);
        var report = await new ModelChecker(new AgentLoop(http)).CheckAsync(
            Model with { Kind = ProviderKind.Gemini }, ModelProbe.Video);
        Assert.Equal(failedTurn, fixture.Requests.Count);
        Assert.Equal(availability, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Video));
        Assert.Equal(failedTurn == 1 ? 403 : 400, report.Results[failedTurn - 1].HttpStatus);
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
        if (failedTurn == 1) Assert.Contains("Skipped", report.Results[1].Message);
    }

    private sealed class GeminiHandler(string answer, int failedTurn = 0) : HttpMessageHandler
    {
        internal readonly List<JsonElement> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal($"{Model.BaseUrl}/models/{Model.Model}:streamGenerateContent?alt=sse", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Assert.False(request.Headers.Contains("x-goog-api-key"));
            Requests.Add(JsonElement.Parse(await request.Content!.ReadAsByteArrayAsync(token)));
            if (Requests.Count == failedTurn)
                return new(failedTurn == 1 ? HttpStatusCode.Forbidden : HttpStatusCode.BadRequest)
                {
                    Content = new StringContent(Sensitive + " invalid video format")
                };

            string value = Requests.Count == 1 ? "OK" : answer;
            var frame = JsonSerializer.Serialize(new
            {
                candidates = new[]
                {
                    new
                    {
                        content = new { parts = new object[] { new { thought = true, text = "blue" }, new { text = value } } },
                        finishReason = "STOP"
                    }
                },
                usageMetadata = new { promptTokenCount = 7, candidatesTokenCount = 3, cachedContentTokenCount = 2 }
            });
            return new(HttpStatusCode.OK) { Content = new StringContent($"data: {frame}\n\n", Encoding.UTF8, "text/event-stream") };
        }
    }
}
