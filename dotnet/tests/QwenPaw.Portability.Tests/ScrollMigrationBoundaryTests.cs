using System.Text.Json;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed class ScrollMigrationBoundaryTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("paw-scroll-input-");
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private string Source => Directory.CreateDirectory(Path.Combine(root.FullName, "source")).FullName;
    private string Target => Path.Combine(root.FullName, "target");

    [Theory]
    [InlineData("null", "light_context_config")]
    [InlineData("[]", "light_context_config")]
    [InlineData("""{"strategy":"private-value"}""", "strategy")]
    [InlineData("""{"strategy":true}""", "strategy")]
    [InlineData("""{"context_compact_config":"private-value"}""", "context_compact_config")]
    [InlineData("""{"context_compact_config":{"enabled":"private-value"}}""", "enabled")]
    [InlineData("""{"context_compact_config":{"compact_threshold_ratio":0.099}}""", "compact_threshold_ratio")]
    [InlineData("""{"context_compact_config":{"compact_threshold_ratio":0.91}}""", "compact_threshold_ratio")]
    [InlineData("""{"context_compact_config":{"compact_threshold_ratio":"0.8"}}""", "compact_threshold_ratio")]
    [InlineData("""{"context_compact_config":{"reserve_threshold_ratio":0}}""", "reserve_threshold_ratio")]
    [InlineData("""{"context_compact_config":{"reserve_threshold_ratio":0.31}}""", "reserve_threshold_ratio")]
    [InlineData("""{"scroll_config":false}""", "scroll_config")]
    [InlineData("""{"scroll_config":{"generate_summaries":1}}""", "generate_summaries")]
    [InlineData("""{"scroll_config":{"allow_unsandboxed":1}}""", "allow_unsandboxed")]
    [InlineData("""{"scroll_config":{"allow_unsandboxed":true,"offload_dialog":"private-value"}}""", "offload_dialog")]
    [InlineData("""{"scroll_config":{"summary_timeout_seconds":1e9999}}""", "summary_timeout_seconds")]
    [InlineData("""{"scroll_config":{"summary_timeout_seconds":0}}""", "summary_timeout_seconds")]
    [InlineData("""{"scroll_config":{"summary_timeout_seconds":3600.001}}""", "summary_timeout_seconds")]
    [InlineData("""{"scroll_config":{"history_retention_days":-1}}""", "history_retention_days")]
    [InlineData("""{"scroll_config":{"history_retention_days":36501}}""", "history_retention_days")]
    [InlineData("""{"scroll_config":{"history_retention_days":3.5}}""", "history_retention_days")]
    [InlineData("""{"scroll_config":{"history_retention_days":true}}""", "history_retention_days")]
    [InlineData("""{"scroll_config":{"history_retention_days":"private-value"}}""", "history_retention_days")]
    [InlineData("""{"tool_result_pruning_config":42}""", "tool_result_pruning_config")]
    [InlineData("""{"tool_result_pruning_config":{"pruning_recent_msg_max_bytes":999}}""", "pruning_recent_msg_max_bytes")]
    [InlineData("""{"tool_result_pruning_config":{"pruning_recent_msg_max_bytes":4000001}}""", "pruning_recent_msg_max_bytes")]
    public void InvalidSettingsReportTheFieldWithoutRevealingTheValue(string light, string field)
    {
        var path = Path.Combine(Source, "agent.json");
        var json = """{"id":"demo","running":{"light_context_config":""" + light + "}}";
        File.WriteAllText(path, json);
        var failure = Assert.Throws<InvalidDataException>(() => UpstreamMigration.Preview(Source, Token));
        Assert.Contains("demo", failure.Message);
        Assert.Contains("agent.json", failure.Message);
        Assert.Contains(field, failure.Message);
        Assert.DoesNotContain("private-value", failure.ToString());
        Assert.Equal(json, File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(Source));
    }

    [Fact]
    public void BrokenRootFallbackCannotEnableAnUnrelatedExplicitAgentOrPublishAPartialProfile()
    {
        File.WriteAllText(Path.Combine(Source, "config.json"), """
            {"agents":{"running":{"light_context_config":{"scroll_config":{"history_retention_days":-1}}}}}
            """);
        var folder = Directory.CreateDirectory(Path.Combine(Source, "workspaces", "alpha"));
        var agent = Path.Combine(folder.FullName, "agent.json");
        File.WriteAllText(agent, """{"id":"alpha","running":{"light_context_config":{"strategy":"native"}}}""");
        var original = UpstreamMigration.Preview(Source, Token);
        Assert.False(Assert.Single(original.Agents).Scroll!.Enabled);
        Directory.CreateDirectory(Path.Combine(Source, "workspaces", "beta"));
        var error = Assert.Throws<InvalidDataException>(() =>
            UpstreamMigration.Apply(Source, Target, original.Fingerprint, Token));
        Assert.Contains("config.json", error.Message);
        Assert.Contains("beta", error.Message);
        Assert.Contains("history_retention_days", error.Message);
        Assert.False(Directory.Exists(Target));
        Assert.Empty(root.EnumerateDirectories(".qwenpaw-transfer-*"));
    }

    [Fact]
    public void DuplicateFieldsAreRejectedBeforeAnythingCanBeApplied()
    {
        File.WriteAllText(Path.Combine(Source, "agent.json"), """
            {"id":"demo","running":{"light_context_config":{"strategy":"native","strategy":"scroll"}}}
            """);
        Assert.ThrowsAny<JsonException>(() => UpstreamMigration.Preview(Source, Token));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void NeitherTheOriginalSettingsNorTheReviewObjectCanGrantAccess()
    {
        File.WriteAllText(Path.Combine(Source, "agent.json"), """
            {"id":"demo","running":{"light_context_config":{
              "strategy":"native",
              "scroll_config":{"allow_cross_agent_recall":true,"enable_history_queries":true,
                "allow_unsandboxed":true,"summary_provider_id":"private-value","recall_page_bytes":99999}
            }}}
            """);
        var plan = UpstreamMigration.Preview(Source, Token);
        var agent = Assert.Single(plan.Agents);
        var fake = agent with { Scroll = agent.Scroll! with { Enabled = true, GenerateSummaries = true } };
        var altered = plan with { Agents = [fake] };
        UpstreamMigration.Apply(Source, Target, altered.Fingerprint, Token);
        using var store = new PawStore(Target);
        var actual = ScrollOptions.Load(store, "demo");
        Assert.Equal(new ScrollOptions(Enabled: false, GenerateSummaries: false), actual);
        Assert.Null(actual.SummaryProviderId);
        Assert.Equal("qwenpaw-local", Assert.Single(store.Providers()).Id);
    }

    [Fact]
    public void ChangingAnIgnoredPrivilegeStillInvalidatesTheReviewedSource()
    {
        var path = Path.Combine(Source, "agent.json");
        const string safe = """
            {"id":"demo","running":{"light_context_config":{"scroll_config":{"allow_unsandboxed":false}}}}
            """;
        File.WriteAllText(path, safe);
        var first = UpstreamMigration.Preview(Source, Token);
        File.WriteAllText(path, safe.Replace("false", "true", StringComparison.Ordinal));
        var second = UpstreamMigration.Preview(Source, Token);
        Assert.Equal(first.Agents[0].Scroll, second.Agents[0].Scroll);
        Assert.NotEqual(first.Fingerprint, second.Fingerprint);
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Apply(Source, Target, first.Fingerprint, Token));
        Assert.False(Directory.Exists(Target));
    }

    [Fact]
    public void ConfigLinksCannotChangeTheRootOrAgentSource()
    {
        if (OperatingSystem.IsWindows()) return;
        var owner = Path.Combine(root.FullName, "outside.json");
        File.WriteAllText(owner, """{"running":{"light_context_config":{}}}""");
        var config = Path.Combine(Source, "config.json");
        File.CreateSymbolicLink(config, owner);
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Preview(Source, Token));
        File.Delete(config);
        File.CreateSymbolicLink(Path.Combine(Source, "agent.json"), owner);
        Assert.Throws<InvalidDataException>(() => UpstreamMigration.Preview(Source, Token));
        Assert.Equal("""{"running":{"light_context_config":{}}}""", File.ReadAllText(owner));
    }

    public void Dispose() => root.Delete(recursive: true);
}
