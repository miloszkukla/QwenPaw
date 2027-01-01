using System.Net;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Providers;
using Xunit;
using static QwenPaw.ModelChecks.Tests.ProbeFixture;

namespace QwenPaw.ModelChecks.Tests;

public sealed class ProviderLoopTests
{
    [Fact]
    public async Task NativeAdapterUsesExactlyFourSyntheticRequestsWithoutSecondToolTurn()
    {
        var fixture = new Handler();
        using var http = new HttpClient(fixture);
        var report = await new ModelChecker(new AgentLoop(http)).CheckAsync(Model, ModelProbe.All);
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.All(report.Results, result => Assert.Equal(CapabilityStatus.Supported, result.Status));
        Assert.Equal(new TokenUsage(28, 12, 8), report.Usage);
        Assert.Equal(4, fixture.Requests.Count);
        Assert.All(fixture.Requests, body =>
        {
            Assert.Equal(Model.Model, body.GetProperty("model").GetString());
            var messages = body.GetProperty("messages");
            Assert.Equal("user", Assert.Single(messages.EnumerateArray()).GetProperty("role").GetString());
            Assert.DoesNotContain(Sensitive, body.GetRawText());
            Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.False(body.TryGetProperty("stop", out _));
            Assert.False(body.TryGetProperty("temperature", out _));
        });
        Assert.False(fixture.Requests[0].TryGetProperty("tools", out _));
        var function = Assert.Single(fixture.Requests[1].GetProperty("tools").EnumerateArray()).GetProperty("function");
        Assert.Equal(ExpectedCall.Name, function.GetProperty("name").GetString());
        var schema = function.GetProperty("parameters");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("code", Assert.Single(schema.GetProperty("required").EnumerateArray()).GetString());
        Assert.False(fixture.Requests[2].TryGetProperty("tools", out _));
        Assert.Contains("data:image/png;base64,", fixture.Requests[2].GetRawText());
        Assert.False(fixture.Requests[3].TryGetProperty("tools", out _));
        Assert.Contains("JSON", fixture.Requests[3].GetRawText());
    }

    [Theory]
    [InlineData(401, AvailabilityStatus.PermissionDenied)]
    [InlineData(403, AvailabilityStatus.PermissionDenied)]
    [InlineData(404, AvailabilityStatus.ModelNotFound)]
    [InlineData(400, AvailabilityStatus.TransientError)]
    public async Task NativeAdapterSanitizedFailuresKeepStatusWithoutRawDetails(int httpStatus, AvailabilityStatus expected)
    {
        var fixture = new Handler { FailAt = 1, Code = (HttpStatusCode)httpStatus };
        using var http = new HttpClient(fixture);
        var report = await new ModelChecker(new AgentLoop(http)).CheckAsync(Model, ModelProbe.All);
        Assert.Equal(expected, report.Availability.Status);
        Assert.Equal(httpStatus, report.Availability.HttpStatus);
        Assert.Equal(httpStatus, report.Results[0].HttpStatus);
        Assert.All(report.Results, r => Assert.Equal(CapabilityStatus.Unknown, r.Status));
        Assert.DoesNotContain(Sensitive, JsonSerializer.Serialize(report));
        Assert.Single(fixture.Requests);
    }

    [Fact]
    public async Task GenericHttp400ForToolsLeavesTextAvailableAndDoesNotClaimLackOfToolSupport()
    {
        var fixture = new Handler { FailAt = 2, Code = HttpStatusCode.BadRequest };
        using var http = new HttpClient(fixture);
        var report = await new ModelChecker(new AgentLoop(http)).CheckAsync(Model, ModelProbe.All);
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unknown, report.StatusOf(ModelProbe.Tools));
        Assert.Equal(400, report.Results[1].HttpStatus);
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Image));
        Assert.Equal(CapabilityStatus.Supported, report.StatusOf(ModelProbe.Structured));
        Assert.Equal(4, fixture.Requests.Count);
    }

    [Fact]
    public async Task OpenAIChatMakesOnlyTheTextRequestWhenVideoIsSelected()
    {
        var fixture = new Handler();
        using var http = new HttpClient(fixture);
        var report = await new ModelChecker(new AgentLoop(http)).CheckAsync(Model, ModelProbe.Video);
        Assert.Equal(AvailabilityStatus.Available, report.Availability.Status);
        Assert.Equal(CapabilityStatus.Unsupported, report.StatusOf(ModelProbe.Video));
        var body = Assert.Single(fixture.Requests);
        Assert.DoesNotContain("video", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(JsonValueKind.String, body.GetProperty("messages")[0].GetProperty("content").ValueKind);
    }

    private sealed class Handler : HttpMessageHandler
    {
        internal readonly List<JsonElement> Requests = [];
        internal HttpStatusCode Code;
        internal int FailAt;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(Model.BaseUrl + "/chat/completions", request.RequestUri?.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            Requests.Add(JsonElement.Parse(await request.Content!.ReadAsStringAsync(token)));
            if (Requests.Count == FailAt)
                return new(Code) { Content = new StringContent(Sensitive) };
            object message = Requests.Count switch
            {
                1 => new { role = "assistant", content = "OK" },
                2 => new
                {
                    role = "assistant", content = "",
                    tool_calls = new[]
                    {
                        new
                        {
                            id = ExpectedCall.Id, type = "function",
                            function = new { name = ExpectedCall.Name, arguments = ExpectedCall.Arguments }
                        }
                    }
                },
                3 => new { role = "assistant", content = "red" },
                4 => new { role = "assistant", content = StructuredAnswer },
                _ => throw new InvalidOperationException("Unexpected additional request.")
            };
            var json = JsonSerializer.Serialize(new
            {
                choices = new[] { new { index = 0, message, finish_reason = Requests.Count == 2 ? "tool_calls" : "stop" } },
                usage = new { prompt_tokens = 7, completion_tokens = 3, prompt_tokens_details = new { cached_tokens = 2 } }
            });
            return new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}