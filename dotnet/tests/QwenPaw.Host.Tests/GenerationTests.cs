using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Host.Tests;

public sealed class GenerationTests
{
    private static ProviderProfile Profile => new("demo", "Demo", ProviderKind.OpenAI, "https://example.org/v1",
        "model-a", "MY_API_KEY", Temperature: .4, Seed: 17);

    [Fact]
    public void OnlyNamedSettingsChangeAndNullClearsASamplingOverride()
    {
        var profile = GenerationParameters.Apply(Profile, """{"max_tokens":500,"top_p":0.95,"temperature":null,"stop":["\n\n","END"]}""");
        Assert.Equal(500, profile.MaxTokens);
        Assert.Equal(.95, profile.TopP);
        Assert.Null(profile.Temperature);
        Assert.Equal(17, profile.Seed);
        Assert.NotNull(profile.Stop);
        Assert.Equal(["\n\n", "END"], profile.Stop);
        Assert.Equal("MY_API_KEY", profile.KeyVariable);
        var shown = GenerationParameters.Describe(profile);
        Assert.DoesNotContain("MY_API_KEY", shown);
        Assert.DoesNotContain("example.org", shown);
        Assert.Equal(.95, JsonElement.Parse(shown).GetProperty("top_p").GetDouble());
        Assert.Null(GenerationParameters.Apply(profile, """{"stop":null}""").Stop);
    }

    [Theory]
    [InlineData("""{"temperature":0.1,"temperature":0.2}""")]
    [InlineData("""{"top_k":10}""")]
    [InlineData("""{"max_tokens":null}""")]
    [InlineData("""{"max_tokens":32768}""")]
    [InlineData("""{"tools":[]}""")]
    [InlineData("""{"key_variable":"X"}""")]
    [InlineData("""{"stop":["\n",null]}""")]
    [InlineData("""{"seed":"10"}""")]
    [InlineData("""{"top_p":0}""")]
    [InlineData("[]")]
    public void UnknownDuplicateAndInvalidValuesAreRejected(string json) =>
        Assert.Throws<ArgumentException>(() => GenerationParameters.Apply(Profile, json));

    [Fact]
    public void ManagedModelsCannotBeEditedThroughTheHttpSamplingPath()
    {
        Assert.Throws<ArgumentException>(() => GenerationParameters.Apply(ModelRouter.Codex, "{}"));
        Assert.Throws<ArgumentException>(() => GenerationParameters.Apply(ModelRouter.Local, "{}"));
    }
}
