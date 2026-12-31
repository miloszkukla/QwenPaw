using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public sealed class LifecycleTests : MarketFixture
{
    [Fact]
    public void UpdateDisablesAndPersistsProvenanceAcrossRestart()
    {
        var before = Market.Install(Market.PreviewMarkdown(Instructions("1.2.0")));
        Workspace.SetSkillEnabled(before.Name, true);
        var reopened = new SkillMarket(new WorkspaceService(Workspace.Root));
        var active = Assert.Single(reopened.ListInstalled("NOTEBOOK"));
        Assert.Equal(before with { Enabled = true }, active);

        var next = reopened.PreviewMarkdown(Instructions("1.10.0", "Take new notes."));
        Assert.True(next.IsUpdate);
        Assert.Equal(active.Revision, next.ExpectedRevision);
        Assert.Throws<InvalidOperationException>(() => Market.Install(next));
        var after = Market.Update(next);
        Assert.NotEqual(before.Revision, after.Revision);
        Assert.Equal("1.10.0", after.Version);
        Assert.False(after.Enabled);
        Assert.Equal(after, Assert.Single(reopened.ListInstalled("notebook")));
        Assert.Throws<InvalidOperationException>(() => Market.Remove(after.Name, before.Revision));
        Market.Remove(after.Name, after.Revision);
        Assert.Empty(reopened.ListInstalled("notebook"));
    }

    [Fact]
    public void PreviewsAreBoundToAWorkspaceAndOperation()
    {
        var preview = Market.PreviewMarkdown(Instructions());
        var other = new SkillMarket(new WorkspaceService(LocalPath("another-agent")));
        Assert.Throws<InvalidOperationException>(() => other.Install(preview));
        Assert.Throws<InvalidOperationException>(() => Market.Update(preview));
        Market.Install(preview);
        Assert.Throws<InvalidOperationException>(() => Market.Install(preview));
        Assert.Empty(other.ListInstalled("notebook"));
    }

    [Fact]
    public void CompetingReviewsCannotOverwriteOneAnother()
    {
        Market.Install(Market.PreviewMarkdown(Instructions()));
        var first = Market.PreviewMarkdown(Instructions("2"));
        var second = Market.PreviewMarkdown(Instructions("3"));
        Market.Update(first);
        Assert.Throws<InvalidOperationException>(() => Market.Update(second));
        Assert.Equal(first.Markdown, Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void ProtectsChangesMadeByExternalEditors()
    {
        var original = Market.Install(Market.PreviewMarkdown(Instructions()));
        var preview = Market.PreviewMarkdown(Instructions("2"));
        Workspace.SetSkillEnabled(original.Name, true);
        string file = Path.Combine(Workspace.Root, "skills", original.Name, "SKILL.md");
        File.AppendAllText(file, "User content.");
        var edited = Assert.Single(Market.ListInstalled("notebook"));
        Assert.True(edited.Modified);
        Assert.False(edited.Enabled);
        Assert.Throws<InvalidOperationException>(() => Market.Update(preview));
        Assert.Throws<InvalidOperationException>(() => Market.PreviewMarkdown(Instructions("3")));
        Assert.Throws<InvalidOperationException>(() => Market.Remove(original.Name));
        Assert.Contains("User content.", File.ReadAllText(file));
    }

    [Fact]
    public void ProtectsBuiltInsAndLocallyAuthoredSkills()
    {
        Assert.Throws<InvalidOperationException>(() => Market.PreviewMarkdown(Instructions(name: "file_reader")));
        Assert.Throws<InvalidOperationException>(() => Market.Remove("file_reader"));
        Workspace.SaveSkill("notebook", Instructions());
        Assert.Throws<InvalidOperationException>(() => Market.PreviewMarkdown(Instructions("2")));
        Assert.Throws<InvalidOperationException>(() => Market.PreviewMarkdown(Instructions(name: "NoteBook")));
        Assert.Throws<InvalidOperationException>(() => Market.Remove("notebook"));
        Assert.False(Assert.Single(Market.ListInstalled("notebook")).Managed);
    }

    [Fact]
    public void NameCollisionsDiscoveredAfterPreviewPreserveUserFiles()
    {
        var preview = Market.PreviewMarkdown(Instructions());
        string occupied = Path.Combine(Workspace.Root, "skills", "notebook");
        Directory.CreateDirectory(occupied);
        string privateNote = Path.Combine(occupied, "draft.md");
        File.WriteAllText(privateNote, "User data");
        Assert.Throws<InvalidOperationException>(() => Market.Install(preview));
        Assert.Equal("User data", File.ReadAllText(privateNote));
        Assert.False(File.Exists(Path.Combine(occupied, "SKILL.md")));
    }

    [Fact]
    public void RemovingAPackagePreservesUnrelatedFiles()
    {
        var original = Market.Install(Market.PreviewMarkdown(Instructions()));
        string note = Path.Combine(Workspace.Root, "skills", original.Name, "draft.md");
        File.WriteAllText(note, "User data");
        Market.Remove(original.Name);
        Assert.Equal("User data", File.ReadAllText(note));
        Assert.False(File.Exists(Path.Combine(Workspace.Root, "skills", original.Name, "SKILL.md")));
    }

    [Theory]
    [InlineData("2.0", "1.99.99")]
    [InlineData("1.10.0", "1.9.9")]
    [InlineData("1.0", "1.0-rc.2")]
    [InlineData("v1.0-rc.10", "1.0-rc.2")]
    public void BlocksVersionDowngrades(string original, string replacement)
    {
        Market.Install(Market.PreviewMarkdown(Instructions(original)));
        Assert.Throws<InvalidOperationException>(() => Market.PreviewMarkdown(Instructions(replacement)));
        Assert.Equal(Instructions(original), Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void SameVersionReplacementRequiresReviewAgain()
    {
        var original = Market.Install(Market.PreviewMarkdown(Instructions()));
        Workspace.SetSkillEnabled(original.Name, true);
        var changed = Market.PreviewMarkdown(Instructions(body: "Changed instructions."));
        Assert.Contains(changed.Warnings, x => x.Contains("version change"));
        Assert.False(Market.Update(changed).Enabled);
        Assert.False(Assert.Single(Market.ListInstalled("notebook")).Enabled);
    }

    [Fact]
    public void IdenticalInstructionsDoNotInvalidatePackageRevisionChecks()
    {
        var before = Market.Install(Market.PreviewArchive(Zip(("SKILL.md", Instructions()), ("README", "First"))));
        var review = Market.PreviewArchive(Zip(("SKILL.md", Instructions()), ("README", "Second")));
        var stale = Market.PreviewArchive(Zip(("SKILL.md", Instructions()), ("README", "Third")));
        var after = Market.Update(review);
        Assert.NotEqual(before.Revision, after.Revision);
        Assert.Throws<InvalidOperationException>(() => Market.Remove(after.Name, before.Revision));
        Assert.Throws<InvalidOperationException>(() => Market.Update(stale));
        Assert.Equal(after, Assert.Single(Market.ListInstalled("notebook")));
    }
}
