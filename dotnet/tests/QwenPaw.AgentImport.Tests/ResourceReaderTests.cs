using System.Runtime.CompilerServices;
using System.Text.Json;

namespace QwenPaw.AgentImport.Tests;

public sealed class ResourceReaderTests
{
    private static ImportScan Read(ImportProvider provider, string root)
    {
        var scan = new ImportScan(new AgentSource(provider, root), TestContext.Current.CancellationToken);
        ResourceReader.Read(scan);
        Assert.All(scan.Drafts, draft => Assert.False(draft.Enabled));
        Assert.Empty(scan.Conversations);
        return scan;
    }

    private static string Example(string provider, [CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "../../../tests/fixtures/portability", provider));

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("resource-fixture-");
        public string Home => Path.Combine(_root.FullName, "home");
        public string Outside => Path.Combine(_root.FullName, "outside");

        public void Put(string relative, string body)
        {
            string path = Path.Combine(Home, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, body);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }

    [Fact]
    public void CodexMiniMatchesTheStandaloneResourcesAndPluginIdentity()
    {
        var scan = Read(ImportProvider.Codex, Example("codex-mini"));
        Assert.Empty(scan.Warnings);
        Assert.Equal(5, scan.Drafts.Count);
        Assert.Contains(new Draft(ImportKind.Marketplace, "codex:mini-market", "mini-market"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Plugin, "expo@mini-market", "Expo"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Mcp, "codex:plugin-mcp:expo@mini-market:expo-docs", "expo-docs"), scan.Drafts);
        var memory = Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Memory);
        Assert.Equal("MEMORY.md", memory.Name);
        Assert.Contains("concise migration reports", memory.Content);
        var skill = Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Skill);
        Assert.Equal("portable-skill", skill.Name);
        Assert.StartsWith("---", skill.Content);
        Assert.DoesNotContain("building-native-ui", JsonSerializer.Serialize(scan.Drafts));
    }

    [Fact]
    public void QoderMiniReadsLedgerAndUserMcpWithoutCopyingConfiguration()
    {
        var scan = Read(ImportProvider.Qoder, Example("qoder-mini"));
        Assert.Empty(scan.Warnings);
        Assert.Equal(6, scan.Drafts.Count);
        Assert.Contains(new Draft(ImportKind.Marketplace, "qoder:local-custom", "local-custom"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Plugin, "mini-plugin@local-custom", "mini-plugin"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Mcp, "qoder:mcp:filesystem", "filesystem"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Mcp, "qoder:plugin-mcp:mini-plugin@local-custom:plugin-report", "plugin-report"),
            scan.Drafts);
        var skill = Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Skill);
        Assert.Equal("portable-qoder", skill.Name);
        Assert.Contains("ordinary QwenPaw tools", skill.Content);
        var memory = Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Memory);
        Assert.Equal("fact.md", memory.Name);
        Assert.Contains("portability contracts", memory.Content);
        Assert.DoesNotContain("example.test", JsonSerializer.Serialize(scan.Drafts));
    }

    [Fact]
    public void ConsolidatedMemorySuppressesAdHocNotesWhileRetainingExtensionResources()
    {
        using var fixture = new Fixture();
        fixture.Put("memories/raw_memories.md", "internal");
        fixture.Put("memories/phase2_workspace_diff.md", "internal");
        fixture.Put("memories/rollout_summaries/run.md", "internal");
        fixture.Put("memories/extensions/ad_hoc/notes/first.md", "first note");
        fixture.Put("memories/extensions/alpha/resources/project-a/nested/item.md", "alpha");
        fixture.Put("memories/extensions/alpha/resources/project-a/scope.json", """{"cwd":"../outside"}""");
        fixture.Put("memories/extensions/alpha/resources/project-b/nested/item.md", "beta");
        var first = Read(ImportProvider.Codex, fixture.Home);
        Assert.Equal(["alpha", "beta", "first note"], first.Drafts.Select(d => d.Content).Order());
        Assert.Equal(3, first.Drafts.Select(d => d.SourceId).Distinct().Count());
        fixture.Put("memories/MEMORY.md", "consolidated");
        fixture.Put("memories/memory_summary.md", "overview");
        fixture.Put("memories/extensions/alpha/resources/project-a/nested/item.md", "changed");
        var after = Read(ImportProvider.Codex, fixture.Home);
        Assert.Equal(["beta", "changed", "consolidated", "overview"], after.Drafts.Select(d => d.Content).Order());
        Assert.Equal(first.Drafts.Single(d => d.Content == "alpha").SourceId,
            after.Drafts.Single(d => d.Content == "changed").SourceId);
        Assert.DoesNotContain("project-a", JsonSerializer.Serialize(after.Drafts));
    }

    [Fact]
    public void QoderGlobalAndProjectMemoryAreDistinctAndSkillsAreLimitedToTheirMarkdown()
    {
        using var fixture = new Fixture();
        fixture.Put("memories/test-account/global/note.md", "global");
        fixture.Put("memories/test-account/projects/work/note.md", "project");
        fixture.Put("projects/old/memory/note.md", "legacy");
        fixture.Put("skills/helper/SKILL.md", "Use the project conventions.");
        fixture.Put("skills/helper/nested/SKILL.md", "nested");
        fixture.Put("skills/helper/scripts/run.ps1", "untrusted");
        fixture.Put("plugins/custom/unlisted/skills/extra/SKILL.md", "plugin-owned");
        var scan = Read(ImportProvider.Qoder, fixture.Home);
        Assert.Equal(["global", "legacy", "project"], scan.Drafts.Where(d => d.Kind == ImportKind.Memory)
            .Select(d => d.Content).Order());
        Assert.Equal(4, scan.Drafts.Select(d => d.SourceId).Distinct().Count());
        var skill = Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Skill);
        Assert.Equal("helper", skill.Name);
        Assert.Equal("Use the project conventions.", skill.Content);
        Assert.DoesNotContain("test-account", JsonSerializer.Serialize(scan.Drafts));
    }

    [Fact]
    public void CodexTomlAndInlinePluginMcpYieldOnlySafeNames()
    {
        using var fixture = new Fixture();
        fixture.Put("config.toml", """
            [mcp_servers.local]
            command = "ignored-executable"
            args = ["ignored-options"]
            [mcp_servers.local.env]
            API_TOKEN = "private-setting"
            [mcp_servers.remote]
            url = "https://example.invalid"
            [plugins."docs@company"]
            enabled = true
            [plugins."absent@company"]
            enabled = false
            [marketplaces.company]
            source = "../outside"
            """);
        fixture.Put("plugins/cache/company/docs/1/.claude-plugin/plugin.json", """
            {"interface":{"displayName":"Docs Helper"},
             "mcpServers":{"lookup":{"url":"https://example.invalid","headers":{"Authorization":"private-setting"}}}}
            """);
        fixture.Put("plugins/cache/company/docs/1/skills/owned/SKILL.md", "plugin skill");
        var scan = Read(ImportProvider.Codex, fixture.Home);
        Assert.Empty(scan.Warnings);
        Assert.Equal(5, scan.Drafts.Count);
        Assert.Contains(new Draft(ImportKind.Marketplace, "codex:company", "company"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Plugin, "docs@company", "Docs Helper"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Mcp, "codex:mcp:local", "local"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Mcp, "codex:mcp:remote", "remote"), scan.Drafts);
        Assert.Contains(new Draft(ImportKind.Mcp, "codex:plugin-mcp:docs@company:lookup", "lookup"), scan.Drafts);
    }

    [Fact]
    public void QoderSettingsOverrideTheLedgerAndDoNotFollowArbitraryInstallPaths()
    {
        using var fixture = new Fixture();
        fixture.Put("settings.json", """{"enabledPlugins":{"active@market":true,"off@market":false}}""");
        fixture.Put("plugins/installed_plugins_v2.json", """
            {"plugins":{"active@market":[{"enabled":false,"version":"2"}],
                        "off@market":[{"enabled":true}],
                        "unknown@market":[{"installPath":"../outside"}]}}
            """);
        fixture.Put("plugins/cache/market/active/2/mcp.json", """
            {"mcpServers":{"local":{"command":"untrusted","args":["private"],"env":{"X":"private"}}}}
            """);
        fixture.Put("plugins/cache/market/off/.mcp.json", """{"mcpServers":{"disabled":{"command":"ignored"}}}""");
        Directory.CreateDirectory(fixture.Outside);
        File.WriteAllText(Path.Combine(fixture.Outside, ".mcp.json"), """{"mcpServers":{"untrusted":{"command":"ignored"}}}""");
        var scan = Read(ImportProvider.Qoder, fixture.Home);
        Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Marketplace);
        Assert.Equal(["active", "unknown"], scan.Drafts.Where(d => d.Kind == ImportKind.Plugin).Select(d => d.Name).Order());
        Assert.Equal(new Draft(ImportKind.Mcp, "qoder:plugin-mcp:active@market:local", "local"),
            Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Mcp));
        Assert.NotEmpty(scan.Warnings);
        Assert.DoesNotContain("outside", JsonSerializer.Serialize(scan.Warnings));
    }

    [Fact]
    public void UnsafeNamesTraversalAndSecretsNeverAppearInDraftsOrWarnings()
    {
        using var fixture = new Fixture();
        fixture.Put("config.toml", """
            [plugins."docs@demo"]
            enabled = true
            [plugins."../private@demo"]
            enabled = true
            [mcp_servers."https://private.invalid"]
            url = "https://private.invalid"
            """);
        fixture.Put("plugins/cache/demo/docs/v1/.codex-plugin/plugin.json",
            """{"displayName":"https://private.invalid","mcpServers":"../mcp.json"}""");
        fixture.Put("plugins/cache/demo/docs/mcp.json", """{"mcpServers":{"private":{"command":"ignored"}}}""");
        fixture.Put("memories/extensions/x/resources/work/credentials.md", "private contents");
        fixture.Put("memories/extensions/x/resources/work/passwords/note.md", "private contents");
        fixture.Put("memories/extensions/x/resources/work/unrelated.md", "API_TOKEN = private");
        fixture.Put("memories/extensions/x/resources/work/link.md", "https://private.invalid");
        fixture.Put("memories/extensions/x/resources/work/dsn.md", "postgresql://private.invalid/db");
        fixture.Put("skills/config/SKILL.md", """{"command":"private executable"}""");
        fixture.Put("skills/script/SKILL.md", "``` bash\nprivate executable\n```");
        fixture.Put("memories/extensions/x/resources/work/note.md", "The token count appears in the footer.");
        fixture.Put("skills/ordinary/SKILL.md", "Authorization: Bearer private");
        var scan = Read(ImportProvider.Codex, fixture.Home);
        Assert.NotEmpty(scan.Warnings);
        Assert.Equal(3, scan.Drafts.Count);
        Assert.Contains(new Draft(ImportKind.Plugin, "docs@demo", "docs"), scan.Drafts);
        Assert.Equal("The token count appears in the footer.", Assert.Single(scan.Drafts, d => d.Kind == ImportKind.Memory).Content);
        Assert.DoesNotContain("private", JsonSerializer.Serialize(new { scan.Drafts, scan.Warnings }));
    }

    [Fact]
    public void MalformedMetadataDoesNotDiscardOtherResourcesOrLeakDiagnostics()
    {
        using var fixture = new Fixture();
        fixture.Put("plugins/installed_plugins_v2.json", """{"plugins": {"untrusted": [], "untrusted": []}}""");
        fixture.Put("mcp.json", """{"mcpServers":{"untrusted": """);
        fixture.Put("skills/help/SKILL.md", "Skill instructions.");
        var qoder = Read(ImportProvider.Qoder, fixture.Home);
        Assert.Equal("help", Assert.Single(qoder.Drafts).Name);
        Assert.NotEmpty(qoder.Warnings);
        Assert.DoesNotContain("untrusted", JsonSerializer.Serialize(qoder.Warnings));
        fixture.Put("config.toml", "[mcp_servers.untrusted");
        var codex = Read(ImportProvider.Codex, fixture.Home);
        Assert.Equal("help", Assert.Single(codex.Drafts).Name);
        Assert.NotEmpty(codex.Warnings);
        Assert.DoesNotContain("untrusted", JsonSerializer.Serialize(codex.Warnings));
    }

    [Fact]
    public void BrokenUnicodeKeysDoNotAbortDiscovery()
    {
        using var fixture = new Fixture();
        fixture.Put("mcp.json", """{"mcpServers":{"\ud800":{"command":"untrusted"}}}""");
        fixture.Put("plugins/installed_plugins_v2.json", """{"plugins": {"test@\udfff": [{}]}}""");
        fixture.Put("skills/help/SKILL.md", "Skill instructions.");
        var scan = Read(ImportProvider.Qoder, fixture.Home);
        Assert.Equal("help", Assert.Single(scan.Drafts).Name);
        Assert.NotEmpty(scan.Warnings);
    }

    [Fact]
    public void LinkedConsolidatedFileDoesNotHideAdHocNotes()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symlinks may require local privileges.");
        using var fixture = new Fixture();
        fixture.Put("memories/extensions/ad_hoc/notes/first.MD", "first note");
        Directory.CreateDirectory(fixture.Outside);
        File.WriteAllText(Path.Combine(fixture.Outside, "raw.md"), "unsafe");
        File.CreateSymbolicLink(Path.Combine(fixture.Home, "memories", "MEMORY.md"),
            Path.Combine(fixture.Outside, "raw.md"));
        var scan = Read(ImportProvider.Codex, fixture.Home);
        Assert.Equal("first note", Assert.Single(scan.Drafts).Content);
        Assert.NotEmpty(scan.Warnings);
    }

    [Fact]
    public void LinksCannotExposeMarkdownOrPluginMetadata()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Creating symlinks may require local privileges.");
        using var fixture = new Fixture();
        fixture.Put("memories/MEMORY.md", "regular");
        Directory.CreateDirectory(fixture.Outside);
        File.WriteAllText(Path.Combine(fixture.Outside, "SKILL.md"), "unsafe");
        Directory.CreateSymbolicLink(Path.Combine(fixture.Home, "skills"), fixture.Outside);
        File.CreateSymbolicLink(Path.Combine(fixture.Home, "memories", "memory_summary.md"),
            Path.Combine(fixture.Outside, "SKILL.md"));
        File.CreateSymbolicLink(Path.Combine(fixture.Home, "config.toml"), Path.Combine(fixture.Outside, "SKILL.md"));
        var scan = Read(ImportProvider.Codex, fixture.Home);
        Assert.Equal("regular", Assert.Single(scan.Drafts).Content);
        Assert.NotEmpty(scan.Warnings);
    }

    [Fact]
    public void CancellationStopsEvenAnEmptyDiscovery()
    {
        using var fixture = new Fixture();
        Directory.CreateDirectory(fixture.Home);
        using var stop = new CancellationTokenSource();
        var scan = new ImportScan(new AgentSource(ImportProvider.Codex, fixture.Home), stop.Token);
        stop.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => ResourceReader.Read(scan));
    }
}
