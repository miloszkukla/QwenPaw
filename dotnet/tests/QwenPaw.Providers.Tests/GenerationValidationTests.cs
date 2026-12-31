using System.Text.Json;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class GenerationValidationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-.01)]
    [InlineData(1.001)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public async Task TopPIsValidatedBeforeNetworkOrFallback(double input)
    {
        var profile = Qwen with { TopP = input };
        var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile));
        var error = await Assert.ThrowsAsync<ProviderException>(() =>
            Collect(new(http), Turn(profile) with { Fallback = Qwen }));
        Assert.Contains("top_p", error.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void BoundsAreExplicitAndZeroValuedControlsDoNotDisappear()
    {
        var profile = Qwen with
        {
            Temperature = 0, TopP = 1, TopK = 1, FrequencyPenalty = 0, PresencePenalty = 0, Seed = 0,
            Stop = [" ", "\r\n", "\t", new string('x', ProviderGeneration.MaxStopLength)]
        };
        Assert.Same(profile, ProviderGeneration.Validate(profile));
        var body = JsonElement.Parse(RequestBody.Create(Endpoint.For(profile), [], [], new Dictionary<string, JsonElement[]>()));
        foreach (var name in new[] { "temperature", "frequency_penalty", "presence_penalty", "seed" })
            Assert.Equal(0, body.GetProperty(name).GetDouble());
        var other = profile with { Temperature = 2, TopK = 100, FrequencyPenalty = -2, PresencePenalty = 2, Seed = int.MaxValue };
        Assert.Same(other, ProviderGeneration.Validate(other));
    }

    [Fact]
    public async Task InvalidNumbersCannotReachSerialization()
    {
        ProviderProfile[] cases =
        [
            Qwen with { Temperature = -.01 }, Qwen with { Temperature = 2.01 }, Qwen with { Temperature = double.NaN },
            Qwen with { TopK = -1 }, Qwen with { TopK = 0 }, Qwen with { TopK = 101 },
            Qwen with { FrequencyPenalty = -2.01 }, Qwen with { FrequencyPenalty = 2.01 },
            Qwen with { FrequencyPenalty = double.PositiveInfinity }, Qwen with { FrequencyPenalty = double.NaN },
            Qwen with { PresencePenalty = -2.01 }, Qwen with { PresencePenalty = 2.01 },
            Qwen with { PresencePenalty = double.NegativeInfinity }, Qwen with { PresencePenalty = double.NaN },
            Qwen with { Seed = -1 }
        ];
        var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        foreach (var profile in cases)
        {
            Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile));
            await Assert.ThrowsAsync<ProviderException>(() => Collect(new(http), Turn(profile)));
        }
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task InvalidStopSequencesStayOutOfDiagnostics()
    {
        string[][] cases =
        [
            [], [""], [null!], ["first", "first"], ["a", "b", "c", "d", "e"], ["private\0value"],
            ["private\uD800"], ["private\uDC00"], ["private" + new string('x', 256)]
        ];
        var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        foreach (string[] invalid in cases)
        {
            var profile = Qwen with { Stop = invalid };
            var local = Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile));
            var remote = await Assert.ThrowsAsync<ProviderException>(() => Collect(new(http), Turn(profile)));
            Assert.DoesNotContain("private", local.ToString());
            Assert.DoesNotContain("private", remote.ToString());
        }
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("TopP", "{}")]
    [InlineData("TopK", "true")]
    [InlineData("FrequencyPenalty", "[]")]
    [InlineData("PresencePenalty", """{"tools":[]}""")]
    [InlineData("Seed", "1.25")]
    [InlineData("Stop", """{"url":"https://wrong.test"}""")]
    [InlineData("Stop", """[{"stream":false}]""")]
    public void GenerationFieldsOnlyAcceptTheirDeclaredTypes(string name, string json)
    {
        string data = $"{{\"{name}\":{json}}}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ProviderProfile>(data));
    }

    [Theory]
    [InlineData("https://dashscope.aliyuncs.com/compatible-mode/v1", true)]
    [InlineData("https://dashscope-intl.aliyuncs.com/compatible-mode/v1", true)]
    [InlineData("https://dashscope-us.aliyuncs.com/compatible-mode/v1", true)]
    [InlineData("https://coding-intl.dashscope.aliyuncs.com/v1", true)]
    [InlineData("https://api.openai.com/v1", false)]
    [InlineData("https://dashscope.aliyuncs.com.other.test/v1", false)]
    [InlineData("https://other.aliyuncs.com/v1", false)]
    [InlineData("https://gateway.test/dashscope.aliyuncs.com/v1", false)]
    public void TopKForChatUsesTheSelectedEndpointRatherThanProfileNames(string url, bool accepted)
    {
        var profile = Qwen with { BaseUrl = url, TopK = 10 };
        Assert.Equal(accepted, ProviderGeneration.Capabilities(profile).TopK);
        if (accepted)
            Assert.Same(profile, ProviderGeneration.Validate(profile));
        else
            Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile));
    }

    [Fact]
    public void AnthropicTemperatureAndNucleusSamplingAreAlternatives()
    {
        var profile = Qwen with { Kind = ProviderKind.Anthropic, Temperature = 1, TopK = 10 };
        Assert.Same(profile, ProviderGeneration.Validate(profile));
        Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile with { TopP = .85 }));
        Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile with { Temperature = 1.01 }));
    }

    [Fact]
    public async Task UnsupportedControlsNeverReachAnotherProtocol()
    {
        var responses = Qwen with { Kind = ProviderKind.Responses };
        var anthropic = Qwen with { Kind = ProviderKind.Anthropic };
        var handler = new ScriptedHandler();
        using var http = new HttpClient(handler);
        ProviderProfile[] cases =
        [
            responses with { TopK = 50 }, responses with { FrequencyPenalty = 0 }, responses with { PresencePenalty = 0 },
            responses with { Seed = 0 }, responses with { Stop = ["END"] },
            anthropic with { FrequencyPenalty = 0 }, anthropic with { PresencePenalty = 0 }, anthropic with { Seed = 0 }
        ];
        foreach (var profile in cases)
        {
            Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile));
            await Assert.ThrowsAsync<ProviderException>(() => Collect(new(http), Turn(profile)));
        }
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void HarnessAndManagedProfilesDoNotAdvertiseAdvancedControls()
    {
        ProviderProfile[] profiles =
        [
            Qwen with { Kind = ProviderKind.Codex, BaseUrl = "codex://local" },
            Qwen with { Id = "qwenpaw-local", BaseUrl = "local://qwenpaw" }
        ];
        foreach (var profile in profiles)
        {
            Assert.Equal(new GenerationCapabilities(), ProviderGeneration.Capabilities(profile));
            Assert.Same(profile, ProviderGeneration.Validate(profile));
            Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile with { TopP = .5 }));
            Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile with { Stop = ["stop"] }));
            Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile with { Temperature = .5 }));
        }

        var session = Qwen with
        {
            Id = "qwenpaw-local", BaseUrl = "http://127.0.0.1:8080/v1",
            KeyVariable = LoopbackCredential.Prefix + "fixture", Temperature = 0
        };
        Assert.Equal(new GenerationCapabilities(Temperature: true), ProviderGeneration.Capabilities(session));
        Assert.Same(session, ProviderGeneration.Validate(session));
        Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(session with { TopP = .9 }));
    }

    [Fact]
    public async Task EquivalentDeserializedStopListsCannotCauseASecondRequest()
    {
        var profile = Qwen with { Stop = ["END", "\n\n"] };
        var fallback = JsonSerializer.Deserialize<ProviderProfile>(JsonSerializer.Serialize(profile));
        var handler = new ScriptedHandler(Json("{}", 404), Answer());
        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<ProviderException>(() => Collect(new(http), Turn(profile) with { Fallback = fallback }));
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task SeparateFallbackRebuildsAllGenerationControls()
    {
        var first = Qwen with { TopP = .7, TopK = 20, Seed = 42, Stop = ["private"] };
        var second = Qwen with { Id = "fallback", BaseUrl = "https://other.test/v1", TopP = .95, Stop = ["END"] };
        var handler = new ScriptedHandler(Json("{}", 404), Answer());
        using var http = new HttpClient(handler);
        var events = await Collect(new(http), Turn(first) with { Fallback = second });
        Assert.Equal("All done.", events[^1].Message!.Text);
        var fallback = handler.Requests[1].Body;
        Assert.False(fallback.TryGetProperty("top_k", out _));
        Assert.False(fallback.TryGetProperty("seed", out _));
        Assert.Equal(.95, fallback.GetProperty("top_p").GetDouble());
        Assert.Equal("END", fallback.GetProperty("stop")[0].GetString());
        Assert.DoesNotContain("private", fallback.GetRawText());
    }
}
