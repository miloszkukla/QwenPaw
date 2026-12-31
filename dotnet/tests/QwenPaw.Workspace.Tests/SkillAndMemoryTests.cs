namespace QwenPaw.Workspace.Tests;

public sealed class SkillAndMemoryTests : WorkspaceFixture
{
    [Fact]
    public async Task TemplatesAreSeededOnceAndRelevantNotesEnterAgentContext()
    {
        Assert.Empty(await Workspace.ReadMemoryAsync(Ct));
        Workspace.InitializeAgentFiles();
        Assert.Contains("Core Long-Term Memory", await Workspace.ReadMemoryAsync(Ct));
        await Workspace.WriteMemoryAsync("Always address me as Priya.", Ct);
        await Workspace.WriteTextAsync("PROFILE.md", "# Name\nPriya", Ct);
        await Workspace.WriteTextAsync("memory/2026-10-11.md", "Release train is Tuesday.\nJam workshop", Ct);
        await Workspace.WriteTextAsync("memory/2026-10-11/projects.md", "The release candidate is signed.", Ct);
        await Workspace.WriteTextAsync("digest/winter.md", "Next ski trip is February.", Ct);
        Workspace.InitializeAgentFiles();
        var restored = new WorkspaceService(Workspace.Root);
        string context = await restored.BuildContextAsync("release train", Ct);
        Assert.Contains("Always address me as Priya.", context);
        Assert.Contains("memory/2026-10-11.md", context);
        Assert.Contains("Release train is Tuesday.", context);
        Assert.DoesNotContain("Jam workshop", context);
        Assert.DoesNotContain("ski trip", context);
        Assert.Contains(restored.ListMemory(), e => e.Path == "digest/winter.md");
        var hits = await restored.SearchMemoryAsync("release train", cancellationToken: Ct);
        Assert.Equal("memory/2026-10-11.md", hits[0].Path);
        Assert.Equal(1, hits[0].Line);
        Assert.Equal(1d, hits[0].Score);
        Assert.Equal(2, hits.Count);
        Assert.True(hits[1].Score < hits[0].Score);
        Assert.Single(await restored.SearchMemoryAsync("release train", minScore: 0.8, cancellationToken: Ct));
    }

    [Fact]
    public async Task FilterTagsAndReportFileCountsAcrossDailyAndDigestNotes()
    {
        await Workspace.WriteTextAsync("memory/first.md", "---\nmemory_tags: [work, travel]\n---\nBooked Oslo", Ct);
        await Workspace.WriteTextAsync("memory/second.md", "Booked Madrid #travel #travel", Ct);
        await Workspace.WriteTextAsync("digest/latest.md", "---\ntags:\n  - work\n---\nBooked meeting", Ct);
        var tags = Workspace.ListMemoryTags(cancellationToken: Ct);
        Assert.Equal(2, tags.Count);
        Assert.All(tags, tag => Assert.Equal(2, tag.FileCount));
        var match = await Tool("memory_search", new { query = "Booked", tags = new[] { "WORK" } });
        Assert.False(match.IsError, match.Text);
        Assert.Contains("memory/first.md:4: Booked Oslo", match.Text);
        Assert.Contains("digest/latest.md:5: Booked meeting", match.Text);
        Assert.DoesNotContain("Madrid", match.Text);
        Assert.Single(Workspace.ListMemoryTags(page: 2, pageSize: 1, cancellationToken: Ct));
    }

    [Fact]
    public async Task BundledSkillsAreRealUpstreamResourcesAndTheirStatePersists()
    {
        var skills = Workspace.ListSkills();
        Assert.Equal(16, skills.Count(s => s.BuiltIn));
        Assert.Contains(skills, s => s.Name == "file_reader" && s.Enabled && s.BuiltIn);
        Assert.Contains("File Reader Toolbox", Workspace.ReadSkill("file_reader"));
        var chinese = await Tool("read_skill", new { name = "file_reader", language = "zh" });
        Assert.False(chinese.IsError, chinese.Text);
        Assert.Equal(Workspace.ReadSkill("file_reader", "zh"), chinese.Text);
        Assert.NotEqual(Workspace.ReadSkill("file_reader"), chinese.Text);
        Assert.Contains("read_file", (await Tool("read_skill", new { name = "file_reader" })).Text);
        Assert.Contains(skills, s => s.Name == "cron" && !s.Enabled);
        Workspace.SetSkillEnabled("file_reader", false);
        var restarted = new WorkspaceService(Workspace.Root);
        Assert.False(Assert.Single(restarted.ListSkills(), s => s.Name == "file_reader").Enabled);
        Assert.True((await Tool("read_skill", new { name = "file_reader" })).IsError);
        Assert.DoesNotContain("file_reader", await Workspace.BuildContextAsync("anything", Ct));
        Assert.Throws<InvalidOperationException>(() => Workspace.SaveSkill("file_reader", "# shadow"));
        Assert.Throws<InvalidOperationException>(() => Workspace.DeleteSkill("file_reader"));
        Workspace.SetSkillEnabled("file_reader", true);
        Assert.Contains("file_reader", await Workspace.BuildContextAsync("anything", Ct));
    }

    [Fact]
    public async Task ACustomSkillIsReviewedAgainstItsExactContents()
    {
        const string markdown = "---\nname: sketch\ndescription: >-\n  Draw simple\n  diagrams\n---\n# Sketch\nDraw one box.";
        var saved = await Tool("save_skill", new { name = "sketch", markdown });
        Assert.False(saved.IsError, saved.Text);
        var skill = Assert.Single(Workspace.ListSkills(), s => s.Name == "sketch");
        Assert.False(skill.BuiltIn);
        Assert.False(skill.Enabled);
        Assert.Equal("Draw simple diagrams", skill.Description);
        Assert.Equal(markdown, Workspace.ReadSkill("sketch"));
        Assert.True((await Tool("read_skill", new { name = "sketch" })).IsError);
        Assert.True((await Tool("read_file", new { file_path = "skills/sketch/SKILL.md" })).IsError);
        Workspace.SetSkillEnabled("sketch", true);
        Assert.Equal(markdown, (await Tool("read_skill", new { name = "sketch" })).Text);
        var context = await Workspace.BuildContextAsync("diagram", Ct);
        Assert.Contains("Draw simple diagrams", context);
        Assert.DoesNotContain("Draw one box.", context);
        await File.AppendAllTextAsync(Local("skills/sketch/SKILL.md"), "\nUpdated outside the app.", Ct);
        Assert.False(Assert.Single(Workspace.ListSkills(), s => s.Name == "sketch").Enabled);
        Assert.True((await Tool("read_skill", new { name = "sketch" })).IsError);
        Workspace.SetSkillEnabled("sketch", true);
        Workspace.SaveSkill("sketch", "# New skill");
        Assert.False(Assert.Single(Workspace.ListSkills(), s => s.Name == "sketch").Enabled);
        Workspace.DeleteSkill("sketch");
        Assert.DoesNotContain(Workspace.ListSkills(), s => s.Name == "sketch");
    }

    [Fact]
    public async Task UnavailableManifestFailsClosedAndNoCredentialsEnterTheCatalog()
    {
        Directory.CreateDirectory(Local("skills/untrusted"));
        await File.WriteAllTextAsync(Local("skills/untrusted/SKILL.md"), "# Data\npassword=unwanted-value", Ct);
        Assert.DoesNotContain(Workspace.ListSkills(), s => s.Name == "untrusted");
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.SetSkillEnabled("untrusted", true));
        Assert.Throws<InvalidDataException>(() => Workspace.SaveSkill("other", "---\nname: mismatch\n---\nData"));
        Assert.Throws<ArgumentException>(() => Workspace.SaveSkill("../outside", "# Data"));
        await File.WriteAllTextAsync(Local("skill.json"), "not-json", Ct);
        Assert.DoesNotContain(Workspace.ListSkills(), s => s.Enabled);
        Assert.True((await Tool("read_skill", new { name = "file_reader" })).IsError);
        Assert.DoesNotContain("unwanted-value", await Workspace.BuildContextAsync("data", Ct));
    }
}
