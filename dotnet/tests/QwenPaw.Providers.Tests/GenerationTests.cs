using System.Text.Json;
using QwenPaw.Core;
using static QwenPaw.Providers.Tests.ProtocolFixture;

namespace QwenPaw.Providers.Tests;

public sealed class GenerationTests
{
    private static ProviderProfile Full => Qwen with
    {
        Temperature = .4, TopP = .85, TopK = 30, FrequencyPenalty = -.5, PresencePenalty = 1.25, Seed = 0,
        Stop = ["\n\n", "END", "完成", "🌱"]
    };

    private static JsonElement Body(ProviderProfile profile)
    {
        var request = Turn(profile);
        return JsonElement.Parse(RequestBody.Create(Endpoint.For(profile), request.History, request.Tools.ToArray(),
            new Dictionary<string, JsonElement[]>()));
    }

    private static string[] Values(JsonElement parent, string name) =>
        parent.GetProperty(name).EnumerateArray().Select(value => value.GetString()!).ToArray();

    [Fact]
    public void OldJsonLoadsWithUnchangedDefaultsAndWritesNoNewFields()
    {
        const string minimal = """
            {"Id":"dashscope","Name":"DashScope","Kind":0,"BaseUrl":"https://dashscope-intl.aliyuncs.com/compatible-mode/v1","Model":"qwen-plus"}
            """;
        var profile = JsonSerializer.Deserialize<ProviderProfile>(minimal);
        Assert.Equal(Qwen, profile);
        Assert.Equal(4096, profile!.MaxTokens);
        Assert.Equal(32768, profile.ContextSize);
        var saved = JsonSerializer.SerializeToElement(profile);
        foreach (string key in new[] { "TopP", "TopK", "FrequencyPenalty", "PresencePenalty", "Seed", "Stop" })
            Assert.False(saved.TryGetProperty(key, out _));
    }

    [Fact]
    public void ExplicitSettingsRoundTripIncludingZeroAndExactUnicode()
    {
        var restored = JsonSerializer.Deserialize<ProviderProfile>(JsonSerializer.Serialize(Full))!;
        Assert.Equal(Full with { Stop = null }, restored with { Stop = null });
        Assert.Equal(Full.Stop, restored.Stop);
        Assert.Equal(0, restored.Seed);
        Assert.Equal(Body(Full).GetRawText(), Body(restored).GetRawText());
    }

    [Theory]
    [InlineData(ProviderKind.OpenAI)]
    [InlineData(ProviderKind.Responses)]
    [InlineData(ProviderKind.Anthropic)]
    [InlineData(ProviderKind.Gemini)]
    [InlineData(ProviderKind.Ollama)]
    public void OmittedControlsStayAbsentAcrossEveryTransport(ProviderKind kind)
    {
        var profile = Qwen with { Kind = kind, BaseUrl = "https://provider.test" };
        var body = Body(profile);
        var settings = kind switch
        {
            ProviderKind.Gemini => body.GetProperty("generationConfig"),
            ProviderKind.Ollama => body.GetProperty("options"),
            _ => body
        };
        foreach (string key in new[] { "temperature", "top_p", "topP", "top_k", "topK", "frequency_penalty",
                     "frequencyPenalty", "presence_penalty", "presencePenalty", "seed", "stop", "stop_sequences", "stopSequences" })
        {
            Assert.False(settings.TryGetProperty(key, out _));
            Assert.False(body.TryGetProperty(key, out _));
        }
    }

    [Fact]
    public async Task DashScopeRoundsKeepAllControlsWithoutChangingTheToolContract()
    {
        var handler = new ScriptedHandler(RequestFile(), Answer());
        using var client = new HttpClient(handler);
        var profile = Full with { ReasoningEffort = "off", ServiceTier = "auto" };
        var events = await Collect(new(client), Turn(profile));
        Assert.Equal("All done.", events[^1].Message!.Text);
        Assert.Equal(2, handler.Requests.Count);
        foreach (var request in handler.Requests)
        {
            var body = request.Body;
            Assert.Equal(.4, body.GetProperty("temperature").GetDouble());
            Assert.Equal(.85, body.GetProperty("top_p").GetDouble());
            Assert.Equal(30, body.GetProperty("top_k").GetInt32());
            Assert.Equal(-.5, body.GetProperty("frequency_penalty").GetDouble());
            Assert.Equal(1.25, body.GetProperty("presence_penalty").GetDouble());
            Assert.Equal(0, body.GetProperty("seed").GetInt32());
            Assert.Equal(profile.Stop, Values(body, "stop"));
            Assert.Equal("auto", body.GetProperty("service_tier").GetString());
            Assert.False(body.GetProperty("enable_thinking").GetBoolean());
            Assert.True(body.GetProperty("stream").GetBoolean());
            Assert.Equal("read_file", body.GetProperty("tools")[0].GetProperty("function").GetProperty("name").GetString());
            Assert.False(body.TryGetProperty("extra_body", out _));
        }
        Assert.Equal("tool", handler.Requests[1].Body.GetProperty("messages")[3].GetProperty("role").GetString());
    }

    [Fact]
    public void OpenAIChatControlsUseOnlyStandardTopLevelFields()
    {
        var profile = Full with { Id = "chat", BaseUrl = "https://api.openai.com/v1", Model = "gpt-4.1", TopK = null };
        var body = Body(profile);
        Assert.Equal(profile.TopP, body.GetProperty("top_p").GetDouble());
        Assert.False(body.TryGetProperty("top_k", out _));
        Assert.Equal(profile.FrequencyPenalty, body.GetProperty("frequency_penalty").GetDouble());
        Assert.Equal(profile.PresencePenalty, body.GetProperty("presence_penalty").GetDouble());
        Assert.Equal(profile.Stop, Values(body, "stop"));
    }

    [Fact]
    public void ResponsesUsesTopPAndRetainsStatelessInput()
    {
        var profile = Qwen with { Kind = ProviderKind.Responses, TopP = .6, ReasoningEffort = "none", ServiceTier = "auto" };
        var body = Body(profile);
        Assert.Equal(.6, body.GetProperty("top_p").GetDouble());
        Assert.Equal("none", body.GetProperty("reasoning").GetProperty("effort").GetString());
        Assert.False(body.GetProperty("store").GetBoolean());
        Assert.Equal("Read notes.", body.GetProperty("input")[1].GetProperty("content").GetString());
        Assert.Equal("auto", body.GetProperty("service_tier").GetString());
        Assert.False(body.TryGetProperty("messages", out _));
        Assert.False(body.TryGetProperty("stop", out _));
    }

    [Fact]
    public void AnthropicMessagesUseStopSequences()
    {
        var profile = Qwen with { Kind = ProviderKind.Anthropic, TopP = .9, TopK = 12, Stop = ["\nHuman:", "\n\n"] };
        var body = Body(profile);
        Assert.Equal(.9, body.GetProperty("top_p").GetDouble());
        Assert.Equal(12, body.GetProperty("top_k").GetInt32());
        Assert.Equal(profile.Stop, Values(body, "stop_sequences"));
        Assert.False(body.TryGetProperty("stop", out _));
        Assert.Equal("Be precise.", body.GetProperty("system").GetString());
        Assert.Equal(profile.MaxTokens, body.GetProperty("max_tokens").GetInt32());
    }

    [Fact]
    public void GeminiUsesCamelCaseWithinGenerationConfig()
    {
        var profile = Full with { Kind = ProviderKind.Gemini, Stop = [.. Full.Stop!, "fifth"] };
        var body = Body(profile);
        var settings = body.GetProperty("generationConfig");
        Assert.Equal(.4, settings.GetProperty("temperature").GetDouble());
        Assert.Equal(.85, settings.GetProperty("topP").GetDouble());
        Assert.Equal(30, settings.GetProperty("topK").GetInt32());
        Assert.Equal(-.5, settings.GetProperty("frequencyPenalty").GetDouble());
        Assert.Equal(1.25, settings.GetProperty("presencePenalty").GetDouble());
        Assert.Equal(0, settings.GetProperty("seed").GetInt32());
        Assert.Equal(profile.Stop, Values(settings, "stopSequences"));
        Assert.Equal(profile.MaxTokens, settings.GetProperty("maxOutputTokens").GetInt32());
        Assert.False(settings.TryGetProperty("top_p", out _));
        Assert.DoesNotContain(body.EnumerateObject(), p => p.Name is "temperature" or "top_p" or "topP" or "seed" or "stop");
    }

    [Fact]
    public void NativeOllamaSendsOptionsAlongsideItsExistingLimits()
    {
        var profile = Full with { Kind = ProviderKind.Ollama, BaseUrl = "http://127.0.0.1:11434" };
        var body = Body(profile);
        var settings = body.GetProperty("options");
        Assert.Equal(.4, settings.GetProperty("temperature").GetDouble());
        Assert.Equal(.85, settings.GetProperty("top_p").GetDouble());
        Assert.Equal(30, settings.GetProperty("top_k").GetInt32());
        Assert.Equal(-.5, settings.GetProperty("frequency_penalty").GetDouble());
        Assert.Equal(1.25, settings.GetProperty("presence_penalty").GetDouble());
        Assert.Equal(0, settings.GetProperty("seed").GetInt32());
        Assert.Equal(profile.Stop, Values(settings, "stop"));
        Assert.Equal(profile.ContextSize, settings.GetProperty("num_ctx").GetInt32());
        Assert.Equal(profile.MaxTokens, settings.GetProperty("num_predict").GetInt32());
        Assert.DoesNotContain(body.EnumerateObject(), p => p.Name is "temperature" or "top_p" or "top_k" or "seed" or "stop");
    }

    [Fact]
    public void OllamaV1FollowsTheChatCompletionsDialect()
    {
        var profile = Full with { Kind = ProviderKind.Ollama, BaseUrl = "http://127.0.0.1:11434/v1/", TopK = null };
        Assert.False(ProviderGeneration.Capabilities(profile).TopK);
        var body = Body(profile);
        Assert.Equal(profile.TopP, body.GetProperty("top_p").GetDouble());
        Assert.Equal(profile.Stop, Values(body, "stop"));
        Assert.False(body.TryGetProperty("options", out _));
        Assert.Throws<ArgumentException>(() => ProviderGeneration.Validate(profile with { TopK = 3 }));
    }

    [Fact]
    public async Task StopStringsAndUnknownExtensionJsonAreInert()
    {
        const string literal = "\",\"messages\":[],\"tools\":[],\"model\":\"other\",\"stream\":false,\"url\":\"https://wrong.test\",\"";
        var json = JsonSerializer.SerializeToNode(Qwen)!.AsObject();
        json["Stop"] = JsonSerializer.SerializeToNode(new[] { literal });
        json["extra_body"] = JsonSerializer.SerializeToNode(new
        {
            messages = Array.Empty<string>(), tools = Array.Empty<string>(), stream = false, Authorization = "private",
            model = "other", url = "https://wrong.test"
        });
        var profile = json.Deserialize<ProviderProfile>()!;
        var handler = new ScriptedHandler(Answer());
        using var client = new HttpClient(handler);
        await Collect(new(client), Turn(profile));
        var request = Assert.Single(handler.Requests);
        Assert.Equal("dashscope-intl.aliyuncs.com", request.Uri.Host);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        var body = request.Body;
        Assert.Equal(literal, Assert.Single(Values(body, "stop")));
        Assert.Equal(Qwen.Model, body.GetProperty("model").GetString());
        Assert.True(body.GetProperty("stream").GetBoolean());
        Assert.Single(body.GetProperty("tools").EnumerateArray());
        Assert.Equal(2, body.GetProperty("messages").GetArrayLength());
        Assert.False(body.TryGetProperty("extra_body", out _));
        Assert.False(body.TryGetProperty("url", out _));
        Assert.DoesNotContain("private", body.GetRawText());
    }
}
