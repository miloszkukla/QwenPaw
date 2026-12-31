using QwenPaw.Core;

namespace QwenPaw.Providers.Tests;

public sealed class CatalogTests
{
    [Fact]
    public void ReadsUpstreamDefaultsWithoutCredentialsOrNetwork()
    {
        var entries = ProviderCatalog.Presets;
        Assert.True(entries.Count >= 30);
        Assert.Equal(entries.Count, entries.Select(p => p.Id).Distinct().Count());
        var qwen = Assert.Single(entries, p => p.Id == "dashscope");
        Assert.Equal(ProviderKind.OpenAI, qwen.Kind);
        Assert.Equal("https://dashscope.aliyuncs.com/compatible-mode/v1", qwen.BaseUrl);
        Assert.Equal("DASHSCOPE_API_KEY", qwen.KeyVariable);
        Assert.Contains(qwen.Model, ProviderCatalog.Models(qwen.Id));
        Assert.Contains(entries, p => p.Kind == ProviderKind.Anthropic);
        Assert.Contains(entries, p => p.Kind == ProviderKind.Responses);
        Assert.Contains(entries, p => p.Kind == ProviderKind.Gemini);
        Assert.Contains(entries, p => p.Kind == ProviderKind.Ollama && p.KeyVariable == null);
        Assert.All(entries, p => Assert.True(Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out _)));
        Assert.Empty(ProviderCatalog.Models("unlisted"));
    }
}
