using System.Text.Json.Nodes;
using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public sealed class RevisionTests : MarketFixture
{
    private string HistoryDirectory => Path.Combine(Workspace.Root, ".qwenpaw", "market-v1");
    private string HistoryFile => Assert.Single(Directory.GetFiles(HistoryDirectory, "*.json"));

    private InstalledSkill InstallFirst() => Market.Install(Market.PreviewMarkdown(Instructions("1")));
    private InstalledSkill UpdateTo(int version) =>
        Market.Update(Market.PreviewMarkdown(Instructions(version.ToString(), $"Instructions for version {version}.")));

    [Fact]
    public void RollbackRestoresOriginalInstructionsAndProvenanceAndRevokesApproval()
    {
        var original = Market.Install(Market.PreviewArchive(Zip(("SKILL.md", Instructions("1")),
            ("references/guide.md", "The original instructions."))));
        string first = Workspace.ReadSkill(original.Name);
        var second = UpdateTo(2);
        Workspace.SetSkillEnabled(second.Name, true);

        var reopened = new SkillMarket(new WorkspaceService(Workspace.Root));
        var entry = Assert.Single(reopened.History(original.Name));
        Assert.Equal(original.Revision, entry.Revision);
        Assert.Equal(original.Source, entry.Source);
        Assert.Equal(original.Slug, entry.Slug);
        Assert.Equal(original.Version, entry.Version);
        Assert.Equal(original.Sha256, entry.Sha256);
        Assert.True(entry.CapturedUtc <= DateTimeOffset.UtcNow);
        var review = reopened.PreviewRollback(original.Name, entry.Revision);
        Assert.True(review.IsRollback);
        Assert.True(review.IsUpdate);
        Assert.False(review.ChecksumVerified);
        Assert.False(review.Scan.Blocked);
        Assert.Equal(first, review.Markdown);
        Assert.Equal(second.Revision, review.ExpectedRevision);
        Assert.Throws<InvalidOperationException>(() => Market.Update(review));
        Assert.Throws<InvalidOperationException>(() => Market.Install(review));
        Assert.True(Assert.Single(Market.ListInstalled(original.Name)).Enabled);
        Assert.Equal(original, Market.Rollback(review));
        Assert.Equal(first, Workspace.ReadSkill(original.Name));
        Assert.Equal(second.Revision, Assert.Single(reopened.History(original.Name)).Revision);
        Assert.Throws<InvalidOperationException>(() => Market.Rollback(review));
        Assert.False(Assert.Single(Market.ListInstalled(original.Name)).Enabled);
    }

    [Fact]
    public void ExplicitRemovalCanBeRecoveredAfterRestartWithoutActivatingTheSkill()
    {
        var original = InstallFirst();
        Workspace.SetSkillEnabled(original.Name, true);
        var review = Market.PreviewRemoval(original.Name);
        Assert.Equal(Instructions("1"), review.Markdown);
        Assert.True(review.Installed.Enabled);
        Market.Uninstall(review);
        Assert.Empty(Market.ListInstalled(original.Name));
        Assert.Throws<InvalidOperationException>(() => Market.Uninstall(review));

        var reopened = new SkillMarket(new WorkspaceService(Workspace.Root));
        var revision = Assert.Single(reopened.History(original.Name));
        var preview = reopened.PreviewRollback(original.Name, revision.Revision);
        Assert.False(preview.IsUpdate);
        Assert.True(preview.IsRollback);
        Assert.Throws<InvalidOperationException>(() => reopened.Install(preview));
        Assert.Equal(original, reopened.Rollback(preview));
        Assert.Empty(reopened.History(original.Name));
    }

    [Fact]
    public void UninstallAndRecoveryNeverRemoveUnrelatedFiles()
    {
        var item = InstallFirst();
        string draft = Path.Combine(Workspace.Root, "skills", item.Name, "draft.md");
        File.WriteAllText(draft, "My draft");
        Market.Uninstall(Market.PreviewRemoval(item.Name));
        Assert.Equal("My draft", File.ReadAllText(draft));
        var restore = Market.PreviewRollback(item.Name, item.Revision);
        Assert.Throws<InvalidOperationException>(() => Market.Rollback(restore));
        Assert.Equal("My draft", File.ReadAllText(draft));
        Assert.Equal(item.Revision, Assert.Single(Market.History(item.Name)).Revision);
        Assert.Empty(Market.ListInstalled(item.Name));
    }

    [Fact]
    public void ReviewsCannotBeReplayedEvenWhenTheActiveRevisionIsIdentical()
    {
        var item = InstallFirst();
        var remove = Market.PreviewRemoval(item.Name);
        var update = Market.PreviewMarkdown(Instructions("3"));
        UpdateTo(2);
        Market.Rollback(Market.PreviewRollback(item.Name, item.Revision));
        Assert.Equal(item, Assert.Single(Market.ListInstalled(item.Name)));
        Assert.Throws<InvalidOperationException>(() => Market.Uninstall(remove));
        Assert.Throws<InvalidOperationException>(() => Market.Update(update));
        Assert.Equal(item, Assert.Single(Market.ListInstalled(item.Name)));
    }

    [Fact]
    public void NewInstallReviewExpiresIfAnotherHostInstalledAndRemovedTheSamePackage()
    {
        var preview = Market.PreviewMarkdown(Instructions("1"));
        var second = new SkillMarket(new WorkspaceService(Workspace.Root));
        var item = second.Install(second.PreviewMarkdown(Instructions("1")));
        second.Remove(item.Name, item.Revision);
        Assert.Throws<InvalidOperationException>(() => Market.Install(preview));
        Assert.Empty(Market.ListInstalled(item.Name));
    }

    [Fact]
    public void StaleRollbackCannotOverwriteNewerContent()
    {
        var original = InstallFirst();
        UpdateTo(2);
        var preview = Market.PreviewRollback(original.Name, original.Revision);
        var latest = UpdateTo(3);
        Assert.Throws<InvalidOperationException>(() => Market.Rollback(preview));
        Assert.Equal(latest, Assert.Single(Market.ListInstalled(original.Name)));
        Assert.Throws<InvalidOperationException>(() => Market.Rollback(Market.PreviewMarkdown(Instructions("4"))));
        Assert.Throws<InvalidOperationException>(() => Market.PreviewRollback(original.Name, "missing"));
    }

    [Fact]
    public void EditedSkillCannotBeReplacedOrUninstalledUsingAnOldDecision()
    {
        var original = InstallFirst();
        UpdateTo(2);
        var uninstall = Market.PreviewRemoval(original.Name);
        var rollback = Market.PreviewRollback(original.Name, original.Revision);
        string file = Path.Combine(Workspace.Root, "skills", original.Name, "SKILL.md");
        File.AppendAllText(file, "User notes.");
        Assert.Throws<InvalidOperationException>(() => Market.Uninstall(uninstall));
        Assert.Throws<InvalidOperationException>(() => Market.Rollback(rollback));
        Assert.Throws<InvalidOperationException>(() => Market.PreviewRemoval(original.Name));
        Assert.EndsWith("User notes.", File.ReadAllText(file));
    }

    [Fact]
    public void RetentionLimitsHistoryToFiveDistinctBackupRevisions()
    {
        var first = InstallFirst();
        for (int version = 2; version <= 8; version++)
            UpdateTo(version);
        var history = Market.History(first.Name);
        Assert.Equal(["7", "6", "5", "4", "3"], history.Select(x => x.Version));
        Assert.Throws<InvalidOperationException>(() => Market.PreviewRollback(first.Name, first.Revision));
        Assert.DoesNotContain(Workspace.ListFiles(recursive: true), x => x.Path.Contains("market-v1"));
        Assert.Single(Directory.GetFiles(HistoryDirectory));
    }

    [Fact]
    public void CrossWorkspaceReviewAndHistoryReplaysAreRejected()
    {
        var item = InstallFirst();
        UpdateTo(2);
        var rollback = Market.PreviewRollback(item.Name, item.Revision);
        var removal = Market.PreviewRemoval(item.Name);
        var other = new WorkspaceService(LocalPath("another"));
        var otherMarket = new SkillMarket(other);
        var otherItem = otherMarket.Install(otherMarket.PreviewMarkdown(Instructions("2", "Instructions for version 2.")));
        Assert.Throws<InvalidOperationException>(() => otherMarket.Rollback(rollback));
        Assert.Throws<InvalidOperationException>(() => otherMarket.Uninstall(removal));
        string destination = Path.Combine(other.Root, ".qwenpaw", "market-v1", Path.GetFileName(HistoryFile));
        File.Copy(HistoryFile, destination, overwrite: true);
        Assert.Throws<InvalidDataException>(() => otherMarket.History(item.Name));
        Assert.Equal(otherItem, Assert.Single(otherMarket.ListInstalled(item.Name)));
    }

    [Theory]
    [InlineData("origin")]
    [InlineData("markdown")]
    [InlineData("entry")]
    [InlineData("unknown")]
    [InlineData("duplicate")]
    public void UntrustedHistoryNeverOverwritesTheCurrentPackage(string change)
    {
        var first = InstallFirst();
        var current = UpdateTo(2);
        var review = Market.PreviewRollback(first.Name, first.Revision);
        var state = JsonNode.Parse(File.ReadAllText(HistoryFile))!;
        var entry = state["Entries"]![0]!;
        switch (change)
        {
            case "origin": entry["Origin"]!["Slug"] = "../../unsafe"; break;
            case "markdown": entry["Markdown"] = Instructions("1", "Changed content."); break;
            case "entry": entry["Revision"] = current.Revision; break;
            case "unknown": state["CanOverrideApproval"] = true; break;
            case "duplicate": state["Entries"]!.AsArray().Add(entry.DeepClone()); break;
        }
        File.WriteAllText(HistoryFile, state.ToJsonString());
        string damaged = File.ReadAllText(HistoryFile);
        Assert.Throws<InvalidDataException>(() => Market.Rollback(review));
        Assert.Throws<InvalidDataException>(() => Market.PreviewRemoval(first.Name));
        Assert.Equal(damaged, File.ReadAllText(HistoryFile));
        Assert.Equal(current, Assert.Single(Market.ListInstalled(first.Name)));
    }
}
