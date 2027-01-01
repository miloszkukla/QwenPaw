using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public sealed class SkillPoolSyncTests : SkillPoolFixture
{
    [Fact]
    public void DistributionTouchesOnlySelectedAgentsAndNeverEnablesANewOrChangedCopy()
    {
        var untouched = Agent("unused");
        var first = Agent("alpha");
        var second = Agent("beta");
        var published = Publish();
        var plan = Pool.PreviewSync(published, [second, first], Ct);
        Assert.Equal(64, plan.Fingerprint.Length);
        Assert.Equal(published, plan.Source);
        Assert.Equal(["beta", "alpha"], plan.Targets.Select(x => x.AgentId));
        Assert.All(plan.Targets, row =>
        {
            Assert.Equal(SkillPoolStatus.Install, row.Status);
            Assert.Null(row.Revision);
            Assert.False(row.Enabled);
        });
        Assert.False(File.Exists(Descriptor(first)));
        Assert.False(File.Exists(Descriptor(second)));
        var reopened = new SkillPool(Profile);
        var same = reopened.PreviewSync(reopened.Inspect("notebook"), [Agent("alpha"), Agent("beta")], Ct);
        Assert.Equal(plan.Fingerprint, same.Fingerprint);
        Assert.NotEqual(plan.Fingerprint, Pool.PreviewSync(published, [first], Ct).Fingerprint);
        var installed = Pool.Sync(plan, Ct);
        Assert.All(installed, row =>
        {
            Assert.Equal(SkillPoolStatus.Installed, row.Status);
            Assert.False(row.Enabled);
            Assert.Equal(Installed(Agent(row.AgentId)).Revision, row.Revision);
        });
        Assert.False(File.Exists(Descriptor(untouched)));
        Assert.Equal(published.Markdown, first.Workspace.ReadSkill("notebook"));
        Assert.Equal(published.Markdown, second.Workspace.ReadSkill("notebook"));
        Assert.All(Pool.Sync(plan, Ct), row => Assert.Equal(SkillPoolStatus.Stale, row.Status));

        first.Workspace.SetSkillEnabled("notebook", true);
        var current = Pool.PreviewSync(published, [first], Ct);
        Assert.True(Assert.Single(current.Targets).Enabled);
        Assert.Equal(SkillPoolStatus.Unchanged, Assert.Single(Pool.Sync(current, Ct)).Status);
        Assert.True(Installed(first).Enabled);
        var changed = Publish("2", "More notes.", published.Revision);
        var update = Pool.PreviewSync(changed, [first], Ct);
        var pending = Assert.Single(update.Targets);
        Assert.Equal(SkillPoolStatus.Update, pending.Status);
        Assert.True(pending.Enabled);
        Assert.Equal(Installed(first).Revision, pending.Revision);
        var result = Assert.Single(Pool.Sync(update, Ct));
        Assert.Equal(SkillPoolStatus.Updated, result.Status);
        Assert.False(result.Enabled);
        Assert.False(Installed(first).Enabled);
        Assert.NotEqual(pending.Revision, result.Revision);
        Assert.Equal(changed.Markdown, first.Workspace.ReadSkill(changed.Name));
        Assert.Equal(published.Markdown, second.Workspace.ReadSkill(changed.Name));
        Assert.Equal(pending.Revision, Assert.Single(new SkillMarket(first.Workspace).History(changed.Name)).Revision);
    }

    [Fact]
    public void LocalEditsUnrelatedInstallationsAndOrphanDirectoriesRemainUntouched()
    {
        var local = Agent("custom");
        var imported = Agent("market");
        var orphan = Agent("orphan");
        var protectedAgent = Agent("protected", new WorkspaceSecurityOptions(ProtectedPaths: ["skills/notebook/**"]));
        var edited = Agent("modified");
        var plain = Agent("ready");
        var first = Publish();
        Pool.Sync(Pool.PreviewSync(first, [edited], Ct), Ct);
        edited.Workspace.SetSkillEnabled("notebook", true);
        File.WriteAllText(Descriptor(edited), Instructions(body: "An independent edit."));
        local.Workspace.SaveSkill("notebook", first.Markdown);
        local.Workspace.SetSkillEnabled("notebook", true);
        var separate = new SkillMarket(imported.Workspace);
        separate.Install(separate.PreviewMarkdown(first.Markdown));
        Directory.CreateDirectory(Path.GetDirectoryName(Descriptor(orphan))!);
        var privateNote = Path.Combine(Path.GetDirectoryName(Descriptor(orphan))!, "owner.md");
        File.WriteAllText(privateNote, "Only for the owner.");

        var next = Publish("2", "A new list.", first.Revision);
        var review = Pool.PreviewSync(next, [local, imported, orphan, protectedAgent, edited, plain], Ct);
        Assert.All(review.Targets.Take(5), row => Assert.Equal(SkillPoolStatus.Conflict, row.Status));
        var result = Pool.Sync(review, Ct);
        Assert.All(result.Take(5), row => Assert.Equal(SkillPoolStatus.Conflict, row.Status));
        Assert.Equal(SkillPoolStatus.Installed, result[^1].Status);
        Assert.True(Installed(local).Enabled);
        Assert.Equal(first.Markdown, local.Workspace.ReadSkill("notebook"));
        Assert.Equal(first.Markdown, imported.Workspace.ReadSkill("notebook"));
        Assert.Contains("independent edit", edited.Workspace.ReadSkill("notebook"));
        Assert.False(Installed(edited).Enabled);
        Assert.False(File.Exists(Descriptor(orphan)));
        Assert.Equal("Only for the owner.", File.ReadAllText(privateNote));
        Assert.False(File.Exists(Descriptor(protectedAgent)));
        Assert.Equal(next.Markdown, plain.Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void ActivationAndTextAreBoundToTheReviewAndOtherTargetsStillApply()
    {
        var flags = Agent("flags");
        var edits = Agent("edits");
        var good = Agent("good");
        var other = Agent("other");
        var old = Publish();
        Pool.Sync(Pool.PreviewSync(old, [flags, edits, good], Ct), Ct);
        var current = Publish("2", "Second revision.", old.Revision);
        var pending = Pool.PreviewSync(current, [flags, edits, good, other], Ct);
        flags.Workspace.SetSkillEnabled("notebook", true);
        var activation = Pool.PreviewSync(current, [flags, edits, good, other], Ct);
        Assert.NotEqual(pending.Fingerprint, activation.Fingerprint);
        File.WriteAllText(Descriptor(edits), Instructions(body: "Keep me."));
        var edited = Pool.PreviewSync(current, [flags, edits, good, other], Ct);
        Assert.NotEqual(activation.Fingerprint, edited.Fingerprint);
        File.WriteAllText(Descriptor(edits), Instructions(body: "Keep me again."));
        Assert.NotEqual(edited.Fingerprint, Pool.PreviewSync(current, [flags, edits, good, other], Ct).Fingerprint);
        var results = Pool.Sync(pending, Ct);
        Assert.Equal([SkillPoolStatus.Stale, SkillPoolStatus.Stale, SkillPoolStatus.Updated, SkillPoolStatus.Installed],
            results.Select(x => x.Status));
        Assert.True(Installed(flags).Enabled);
        Assert.Equal(old.Markdown, flags.Workspace.ReadSkill("notebook"));
        Assert.Contains("Keep me again.", edits.Workspace.ReadSkill("notebook"));
        Assert.Equal(current.Markdown, good.Workspace.ReadSkill("notebook"));
        Assert.Equal(current.Markdown, other.Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void SourceChangesOrRemovalInvalidateEveryPendingTargetIncludingAfterRollback()
    {
        var first = Publish();
        var targets = new[] { Agent("one"), Agent("two") };
        var proposed = Pool.PreviewSync(first, targets, Ct);
        var changed = Publish("2", "Updated.", first.Revision);
        Assert.Throws<InvalidOperationException>(() => Pool.Sync(proposed, Ct));
        Assert.Throws<InvalidOperationException>(() => Pool.PreviewSync(first, targets, Ct));
        Pool.Remove(changed);
        Assert.Throws<InvalidOperationException>(() => Pool.Sync(proposed, Ct));
        Pool.Save(Pool.PreviewRollback("notebook", first.Revision));
        var restored = Pool.Inspect("notebook");
        Assert.Equal(first.Revision, restored.Revision);
        Assert.NotEqual(first.Fingerprint, restored.Fingerprint);
        Assert.NotEqual(proposed.Fingerprint, Pool.PreviewSync(restored, targets, Ct).Fingerprint);
        Assert.Throws<InvalidOperationException>(() => Pool.Sync(proposed, Ct));
        Assert.All(targets, target => Assert.False(File.Exists(Descriptor(target))));
    }

    [Fact]
    public void ANewerAgentVersionCannotBeDowngradedByRollingBackThePool()
    {
        var first = Publish();
        var second = Publish("2", "Added more.", first.Revision);
        var agent = Agent("reader");
        Pool.Sync(Pool.PreviewSync(second, [agent], Ct), Ct);
        Pool.Save(Pool.PreviewRollback("notebook", first.Revision, second.Revision));
        var plan = Pool.PreviewSync(Pool.Inspect("notebook"), [agent], Ct);
        Assert.Equal(SkillPoolStatus.Conflict, Assert.Single(plan.Targets).Status);
        Assert.Equal(SkillPoolStatus.Conflict, Assert.Single(Pool.Sync(plan, Ct)).Status);
        Assert.Equal(second.Markdown, agent.Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void AChangedTargetHistoryCannotReuseAnEarlierReviewOfTheSameVersion()
    {
        var target = Agent("reader");
        var first = Publish();
        Pool.Sync(Pool.PreviewSync(first, [target], Ct), Ct);
        var current = Publish("2", "Second edition.", first.Revision);
        var review = Pool.PreviewSync(current, [target], Ct);
        var owner = new SkillMarket(target.Workspace);
        var original = Installed(target);
        owner.Remove("notebook", original.Revision);
        owner.Rollback(owner.PreviewRollback("notebook", original.Revision));
        Assert.Equal(original, Installed(target));
        Assert.NotEqual(review.Fingerprint, Pool.PreviewSync(current, [target], Ct).Fingerprint);
        Assert.Equal(SkillPoolStatus.Stale, Assert.Single(Pool.Sync(review, Ct)).Status);
        Assert.Equal(first.Markdown, target.Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void ADeletedOrCorruptWorkspaceFailsIndividuallyAndCannotBeRecreatedBySync()
    {
        var removed = Agent("removed");
        var corrupt = Agent("corrupt");
        var ready = Agent("ready");
        var source = Publish();
        var plan = Pool.PreviewSync(source, [removed, corrupt, ready], Ct);
        Directory.Delete(removed.Workspace.Root);
        File.WriteAllText(Path.Combine(corrupt.Workspace.Root, "skill.json"), "invalid json");
        var next = Pool.PreviewSync(source, [removed, corrupt, ready], Ct);
        Assert.Equal([SkillPoolStatus.Failed, SkillPoolStatus.Failed, SkillPoolStatus.Install],
            next.Targets.Select(x => x.Status));
        var rows = Pool.Sync(plan, Ct);
        Assert.Equal([SkillPoolStatus.Failed, SkillPoolStatus.Failed, SkillPoolStatus.Installed],
            rows.Select(x => x.Status));
        Assert.False(Directory.Exists(removed.Workspace.Root));
        Assert.Equal("invalid json", File.ReadAllText(Path.Combine(corrupt.Workspace.Root, "skill.json")));
        Assert.Equal(source.Markdown, ready.Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void APreviouslyUnchangedTargetReportsStalenessAndCannotReactivateItself()
    {
        var reader = Agent("reader");
        var source = Publish();
        Pool.Sync(Pool.PreviewSync(source, [reader], Ct), Ct);
        var plan = Pool.PreviewSync(source, [reader], Ct);
        Assert.Equal(SkillPoolStatus.Unchanged, Assert.Single(plan.Targets).Status);
        reader.Workspace.SaveSkill(source.Name, Instructions(body: "A private edit."));
        Assert.Equal(SkillPoolStatus.Stale, Assert.Single(Pool.Sync(plan, Ct)).Status);
        Assert.Contains("A private edit.", reader.Workspace.ReadSkill(source.Name));
        Assert.False(Installed(reader).Enabled);
    }

    [Fact]
    public void SameVersionEditsWarnBeforeUpdatingAndPreserveUnrelatedFiles()
    {
        var reader = Agent("reader");
        var source = Publish();
        Pool.Sync(Pool.PreviewSync(source, [reader], Ct), Ct);
        var note = Path.Combine(Path.GetDirectoryName(Descriptor(reader))!, "owner.md");
        File.WriteAllText(note, "Keep this note.");
        var edited = Publish("1.0", "Another wording.", source.Revision);
        var review = Pool.PreviewSync(edited, [reader], Ct);
        Assert.Contains("without a version change", Assert.Single(review.Targets).Message);
        Assert.Equal(SkillPoolStatus.Updated, Assert.Single(Pool.Sync(review, Ct)).Status);
        Assert.Equal("Keep this note.", File.ReadAllText(note));
        Assert.Equal(edited.Markdown, reader.Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void CopyingATargetPackageFromAnotherProfileCannotAuthorizeAnUpdate()
    {
        var alice = Agent("alice");
        var initial = Publish();
        Pool.Sync(Pool.PreviewSync(initial, [alice], Ct), Ct);
        var unrelated = new SkillPool(LocalPath("another"));
        var other = Path.Combine(LocalPath("another"), "workspaces", Path.GetFileName(alice.Workspace.Root));
        var target = new SkillPoolTarget("alice", new WorkspaceService(other));
        Directory.CreateDirectory(Path.GetDirectoryName(Descriptor(target))!);
        File.Copy(Descriptor(alice), Descriptor(target));
        File.Copy(Path.Combine(alice.Workspace.Root, "skill.json"), Path.Combine(other, "skill.json"));
        var replacement = unrelated.Save(unrelated.PreviewSave(Instructions("2", "Independent.")));
        var review = unrelated.PreviewSync(unrelated.Inspect(replacement.Name), [target], Ct);
        Assert.Equal(SkillPoolStatus.Conflict, Assert.Single(review.Targets).Status);
        Assert.Equal(SkillPoolStatus.Conflict, Assert.Single(unrelated.Sync(review, Ct)).Status);
        Assert.Equal(initial.Markdown, target.Workspace.ReadSkill("notebook"));
    }

    [Fact]
    public void ExcessiveTargetListsAreRejectedBeforeAnyDistribution()
    {
        var first = Publish();
        var chosen = Enumerable.Range(1, SkillPool.MaximumTargets + 1).Select(i => Agent($"agent{i}")).ToArray();
        Assert.Throws<ArgumentException>(() => Pool.PreviewSync(first, chosen, Ct));
        Assert.All(chosen, agent => Assert.False(File.Exists(Descriptor(agent))));
    }

    [Fact]
    public void ALinkedSkillDirectoryAndCanceledBatchNeverPublish()
    {
        var agent = Agent("one");
        var published = Publish();
        var plan = Pool.PreviewSync(published, [agent], Ct);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => Pool.PreviewSync(published, [agent], cancel.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => Pool.Sync(plan, cancel.Token));
        Assert.False(File.Exists(Descriptor(agent)));
        if (OperatingSystem.IsWindows()) return;
        var external = Directory.CreateDirectory(LocalPath("elsewhere"));
        Directory.CreateSymbolicLink(Path.Combine(agent.Workspace.Root, "skills"), external.FullName);
        Assert.Equal(SkillPoolStatus.Failed, Assert.Single(Pool.Sync(plan, Ct)).Status);
        Assert.Empty(external.EnumerateFileSystemInfos());
    }
}
