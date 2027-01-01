using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public sealed class SkillPoolBuiltInTests : SkillPoolFixture
{
    [Theory]
    [InlineData("en")]
    [InlineData("zh")]
    public void TextOnlyBuiltInsUseReviewedLanguageSpecificCopies(string language)
    {
        var listed = Pool.ListBuiltIns(language);
        Assert.NotEmpty(listed);
        Assert.All(listed, item =>
        {
            Assert.Equal(language, item.Language);
            Assert.Equal($"builtin-{language}-{item.Name}", item.PoolName);
            Assert.False(item.Installed || item.UpdateAvailable);
        });
        Assert.True(Assert.Single(listed, item => item.Name == "pdf").Blocked);
        Assert.Throws<InvalidDataException>(() => Pool.PreviewBuiltIn("pdf", language));
        var selected = Assert.Single(listed, item => item.Name == "make_plan");
        Assert.False(selected.Blocked);
        var draft = Pool.PreviewBuiltIn(selected.Name, language);
        Assert.True(draft.BuiltIn);
        Assert.Equal(selected.PoolName, draft.Name);
        Assert.Equal(selected.Version, draft.Version);
        Assert.False(draft.Scan.Blocked);
        Assert.Empty(Pool.List());
        var item = Pool.Save(draft);
        Assert.True(item.BuiltIn);
        Assert.False(item.Enabled);
        var entry = Pool.Inspect(selected.PoolName);
        var owner = Agent("reviewer");
        var packaged = owner.Workspace.ReadSkill(selected.Name, language);
        Assert.Equal(packaged.Replace("\nname: " + selected.Name, "\nname: " + selected.PoolName,
            StringComparison.Ordinal), entry.Markdown);
        var plan = Pool.PreviewSync(entry, [owner], Ct);
        Assert.Equal(SkillPoolStatus.Installed, Assert.Single(Pool.Sync(plan, Ct)).Status);
        Assert.Equal(entry.Markdown, owner.Workspace.ReadSkill(entry.Name));
        Assert.False(Installed(owner, entry.Name).Enabled);
        Assert.Equal(packaged, owner.Workspace.ReadSkill(selected.Name, language));
        var after = Assert.Single(Pool.ListBuiltIns(language), x => x.Name == selected.Name);
        Assert.True(after.Installed);
        Assert.False(after.UpdateAvailable || after.Blocked);
        var refresh = Pool.PreviewBuiltIn(selected.Name, language, item.Revision);
        Assert.Equal(item.Revision, refresh.Revision);
        Assert.Equal(item, Pool.Save(refresh));
        Assert.Equal(entry.Fingerprint, Pool.Inspect(selected.PoolName).Fingerprint);
        Assert.Empty(Pool.History(item.Name));
    }

    [Fact]
    public void OlderPackagedCopiesNeedBothAnExplicitUpdateAndASeparateSync()
    {
        const string alias = "builtin-en-make_plan";
        var legacyPool = new SkillMarket(new WorkspaceService(CatalogRoot));
        var old = legacyPool.Install(legacyPool.PreviewMarkdown(Instructions("0.1", "Earlier edition.", alias)));
        var source = Pool.Inspect(alias);
        var reader = Agent("reader");
        Pool.Sync(Pool.PreviewSync(source, [reader], Ct), Ct);
        reader.Workspace.SetSkillEnabled(alias, true);
        var item = Assert.Single(Pool.ListBuiltIns(), x => x.PoolName == alias);
        Assert.True(item.Installed && item.UpdateAvailable);
        Assert.Throws<InvalidOperationException>(() => Pool.PreviewBuiltIn("make_plan"));
        Assert.Throws<InvalidOperationException>(() => Pool.PreviewBuiltIn("make_plan", "en", "wrong"));
        var refresh = Pool.PreviewBuiltIn("make_plan", "en", old.Revision);
        Assert.True(refresh.IsUpdate);
        Assert.Equal(old.Revision, Pool.Inspect(alias).Revision);
        Pool.Save(refresh);
        Assert.True(Installed(reader, alias).Enabled);
        Assert.Equal(source.Markdown, reader.Workspace.ReadSkill(alias));
        Assert.Equal(old.Revision, Assert.Single(Pool.History(alias)).Revision);
        var latest = Pool.Inspect(alias);
        var update = Pool.PreviewSync(latest, [reader], Ct);
        Assert.Equal(SkillPoolStatus.Update, Assert.Single(update.Targets).Status);
        Assert.Equal(SkillPoolStatus.Updated, Assert.Single(Pool.Sync(update, Ct)).Status);
        Assert.False(Installed(reader, alias).Enabled);
        Assert.Equal(latest.Markdown, reader.Workspace.ReadSkill(alias));
    }

    [Fact]
    public void CustomContentCannotClaimAnEmbeddedSkillOrItsReservedAlias()
    {
        const string alias = "builtin-en-make_plan";
        Assert.Throws<ArgumentException>(() => Pool.ListBuiltIns("other"));
        Assert.Throws<ArgumentException>(() => Pool.PreviewBuiltIn("make_plan", "../zh"));
        Assert.Throws<InvalidOperationException>(() => Pool.PreviewBuiltIn("notebook"));
        Assert.Throws<InvalidOperationException>(() => Pool.PreviewSave(Instructions(name: "make_plan")));
        Assert.Throws<InvalidOperationException>(() => Pool.PreviewSave(Instructions(name: alias)));
        Assert.Throws<InvalidOperationException>(() =>
            Pool.PreviewArchive(Zip(("SKILL.md", Instructions(name: alias.ToUpperInvariant())))));
        var current = Pool.Save(Pool.PreviewBuiltIn("make_plan"));
        Assert.Throws<InvalidOperationException>(() => Pool.PreviewSave(Instructions("3", "Replaced.", alias), current.Revision));
        Assert.Equal(current.Revision, Pool.Inspect(alias).Revision);
    }
}
