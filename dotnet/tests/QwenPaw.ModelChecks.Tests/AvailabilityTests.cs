using System.Net;
using System.Text.Json;
using QwenPaw.Core;
using Xunit;
using static QwenPaw.ModelChecks.Tests.ProbeFixture;

namespace QwenPaw.ModelChecks.Tests;

public sealed class AvailabilityTests
{
    [Theory]
    [InlineData("API error (status=401): unauthorized", 401, AvailabilityStatus.PermissionDenied, false)]
    [InlineData("status_code:403", 403, AvailabilityStatus.PermissionDenied, false)]
    [InlineData("status code = 404", 404, AvailabilityStatus.ModelNotFound, false)]
    [InlineData("Error code: 404", 404, AvailabilityStatus.ModelNotFound, false)]
    [InlineData("HTTP 429 rate limit exceeded", 429, AvailabilityStatus.RateLimited, true)]
    [InlineData("HTTP 503", 503, AvailabilityStatus.TransientError, true)]
    [InlineData("HTTP 408", 408, AvailabilityStatus.TransientError, true)]
    [InlineData("request timed out", null, AvailabilityStatus.TransientError, true)]
    [InlineData("status=400: Chat completions is not supported", 400, AvailabilityStatus.IncompatibleApi, false)]
    [InlineData("status=400: The tool call is not supported", 400, AvailabilityStatus.TransientError, true)]
    [InlineData("Unsupported endpoint", null, AvailabilityStatus.IncompatibleApi, false)]
    [InlineData("HTTP 404: unsupported endpoint", 404, AvailabilityStatus.IncompatibleApi, false)]
    [InlineData("permission_denied", null, AvailabilityStatus.PermissionDenied, false)]
    [InlineData("Invalid API key", null, AvailabilityStatus.PermissionDenied, false)]
    [InlineData("HTTP 400 model_not_found", 400, AvailabilityStatus.ModelNotFound, false)]
    [InlineData("HTTP 503: unsupported tool calling", 503, AvailabilityStatus.TransientError, true)]
    [InlineData("该账户无权限", null, AvailabilityStatus.PermissionDenied, false)]
    [InlineData("模型已下线", null, AvailabilityStatus.ModelNotFound, false)]
    [InlineData("该模型不支持对话", null, AvailabilityStatus.IncompatibleApi, false)]
    [InlineData("4290 40401", null, AvailabilityStatus.TransientError, true)]
    [InlineData("HTTP 999", null, AvailabilityStatus.TransientError, true)]
    [InlineData("check sign-in", null, AvailabilityStatus.Unverified, true)]
    public async Task UpstreamAvailabilityClassificationIsRedactedAndSkipsOptionalProbes(
        string detail, int? status, AvailabilityStatus expected, bool retryable)
    {
        var fixture = new ProbeFixture
        {
            Reply = (_, _, _) => throw new InvalidOperationException(detail + " " + Sensitive)
        };
        var report = await fixture.Check();
        Assert.Equal(expected, report.Availability.Status);
        Assert.Equal(status, report.Availability.HttpStatus);
        Assert.Equal(retryable, report.Availability.Retryable);
        Assert.Equal(FakeClock.Start, report.Availability.CheckedAt);
        Assert.Equal(expected == AvailabilityStatus.IncompatibleApi ? CapabilityStatus.Unsupported : CapabilityStatus.Unknown,
            report.StatusOf(ModelProbe.Text));
        Assert.Single(fixture.Requests);
        Assert.Equal(4, fixture.Observations.Count);
        Assert.All(report.Results.Skip(1), result =>
        {
            Assert.Equal(CapabilityStatus.Unknown, result.Status);
            Assert.Null(result.HttpStatus);
            Assert.Null(result.Usage);
            Assert.Null(result.FirstOutputMilliseconds);
            Assert.Contains("Skipped", result.Message);
        });
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
        Assert.Null(report.Usage);
    }

    [Theory]
    [InlineData(ModelProbe.Tools, "The tool call is not supported")]
    [InlineData(ModelProbe.Tools, "This model does not support tools")]
    [InlineData(ModelProbe.Tools, "Function calling is not supported")]
    [InlineData(ModelProbe.Tools, "Tool calling not supported")]
    [InlineData(ModelProbe.Tools, "该模型不支持工具调用")]
    [InlineData(ModelProbe.Image, "Images are not supported")]
    [InlineData(ModelProbe.Image, "Image input not supported")]
    [InlineData(ModelProbe.Image, "This model does not support image input")]
    [InlineData(ModelProbe.Image, "This model only supports text input")]
    [InlineData(ModelProbe.Image, "不支持图片")]
    [InlineData(ModelProbe.Structured, "Structured output is not supported")]
    [InlineData(ModelProbe.Structured, "不支持结构化输出")]
    public async Task ExplicitFeatureRejectionDoesNotDowngradeHealthyChat(ModelProbe probe, string detail)
    {
        var fixture = new ProbeFixture
        {
            Reply = (kind, _, _) => kind == probe
                ? throw new HttpRequestException(detail + " " + Sensitive, null, HttpStatusCode.BadRequest)
                : Task.FromResult(Success(kind))
        };
        var report = await fixture.Check();
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(probe));
        Assert.Equal(400, report.Results.Single(o => o.Probe == probe).HttpStatus);
        Assert.All(report.Results.Where(r => r.Probe != probe), item => Assert.Equal(CapabilityStatus.Supported, item.Status));
        Assert.Equal(4, fixture.Requests.Count);
        Assert.Equal(new TokenUsage(15, 9, 6), report.Usage);
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(429)]
    [InlineData(503)]
    public async Task AccessRateAndOutageFailuresCannotDisproveImageSupport(int status)
    {
        var fixture = new ProbeFixture
        {
            Reply = (kind, _, _) => kind == ModelProbe.Image
                ? throw new HttpRequestException("Images are not supported. " + Sensitive, null, (HttpStatusCode)status)
                : Task.FromResult(Success(kind))
        };
        var report = await fixture.Check();
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Image));
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Structured));
        Assert.Equal(status, report.Results[2].HttpStatus);
        Assert.Equal(3, fixture.Requests.Count);
    }

    [Theory]
    [InlineData("Bad image encoding")]
    [InlineData("Invalid image format")]
    [InlineData("Unsupported image MIME type")]
    [InlineData("This model does not support tools")]
    [InlineData("Unsupported parameter: top_p")]
    [InlineData("The service returned invalid JSON")]
    public async Task AmbiguousRejectionOrAnUnrelatedFeatureIsUnknown(string detail)
    {
        var fixture = new ProbeFixture
        {
            Reply = (kind, _, _) => kind == ModelProbe.Image
                ? throw new HttpRequestException(detail, null, HttpStatusCode.UnprocessableEntity)
                : Task.FromResult(Success(kind))
        };
        var report = await fixture.Check();
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Image));
        Assert.Equal(422, report.Results[2].HttpStatus);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Structured));
    }

    [Fact]
    public async Task TypedHttpStatusOverridesStatusExtractedFromDetail()
    {
        var fixture = new ProbeFixture
        {
            Reply = (_, _, _) => throw new HttpRequestException("HTTP 404", null, HttpStatusCode.Forbidden)
        };
        var report = await fixture.Check();
        Assert.Equal(403, report.Availability.HttpStatus);
        Assert.Equal(AvailabilityStatus.PermissionDenied, report.Availability.Status);
    }

    [Fact]
    public async Task ExplicitlyChangedProviderInvalidatesAttribution()
    {
        foreach (var other in new[]
        {
            Model with { Id = "other" }, Model with { Model = "other" }, Model with { BaseUrl = "https://other.invalid" },
            Model with { Kind = ProviderKind.Codex }, Model with { KeyVariable = "OTHER" }
        })
        {
            var fixture = new ProbeFixture
            {
                Reply = (_, _, _) => Task.FromResult(new[] { Count(), Count() with { ActiveProvider = other }, Answer("OK") })
            };
            var report = await fixture.Check();
            Assert.Equal(AvailabilityStatus.Unverified, report.Availability.Status);
            Assert.Equal("unverified", report.Availability.Verification);
            Assert.All(report.Results, result => Assert.Equal(CapabilityStatus.Unknown, result.Status));
            Assert.Null(report.Usage);
            Assert.Single(fixture.Requests);
        }
    }

    [Fact]
    public async Task CanceledTransportWithNoCallerCancellationIsATransientFailure()
    {
        var fixture = new ProbeFixture { Reply = (_, _, _) => throw new OperationCanceledException(Sensitive) };
        var report = await fixture.Check();
        Assert.Equal(AvailabilityStatus.TransientError, report.Availability.Status);
        Assert.True(report.Availability.Retryable);
        Assert.Equal("unverified", report.Availability.Verification);
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
        Assert.Single(fixture.Requests);
    }
}