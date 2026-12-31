namespace QwenPaw.Market;

public sealed partial class SkillMarket
{
    private InstalledSkill Installed(string name)
    {
        var item = ListInstalled(name).SingleOrDefault(x => x.Name == name);
        if (item == null || !item.Managed || item.Modified)
            throw new InvalidOperationException("Select an unchanged market installation.");
        return item;
    }

    /// <summary>Fetch only the selected update. A search result is never itself an authorization.</summary>
    public async Task<SkillPreview> PreviewUpdateAsync(string name, MarketItem item,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var current = Installed(name);
        if (current.Source != item.Source || current.Slug != item.Slug)
            throw new InvalidOperationException("Select an update from the installed publisher and catalog.");
        string? token = CheckHistory(name, current.Revision).Token;
        var preview = await PreviewAsync(item, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (preview.Name != name || current.Revision != preview.ExpectedRevision || token != preview.HistoryToken)
            throw new InvalidOperationException("The selected skill changed while fetching an update.");
        return preview;
    }

    public SkillRemovalPreview PreviewRemoval(string name) => UnderLock(() =>
    {
        var current = Installed(name);
        var history = CheckHistory(name, current.Revision);
        var markdown = workspace.ReadSkill(name);
        if (workspace.GetSkillOrigin(name)?.Revision != Digest(Utf8.GetBytes(markdown)))
            throw new InvalidOperationException("The installed text changed during preview.");
        return new SkillRemovalPreview(workspace.Root, current, markdown, history.Token);
    });

    public void Uninstall(SkillRemovalPreview preview)
    {
        UnderLock(() =>
        {
            var item = preview.Installed;
            if (preview.Root != workspace.Root || item != Installed(item.Name) ||
                preview.Markdown != workspace.ReadSkill(item.Name))
                throw new InvalidOperationException("Review this installation again before removing it.");
            return SaveBeforeChange(item.Name, item.Revision, null, preview.HistoryToken, () =>
            {
                workspace.DeleteImportedSkill(item.Name, item.Revision);
                return true;
            });
        });
    }

    private (HistorySnapshot Snapshot, SavedSkill[] Entries) AvailableHistory(string name)
    {
        var active = workspace.GetSkillOrigin(name);
        if (active != null && (!ValidOrigin(name, active) || Installed(name).Revision != active.PackageRevision))
            throw new InvalidOperationException("This skill has no trustworthy package identity.");
        var history = CheckHistory(name, active?.PackageRevision);
        return (history, history.Data.Entries.Where(item => active == null ||
            item.Revision != active.PackageRevision && item.Origin.Source == active.Source &&
            item.Origin.Slug == active.Slug).ToArray());
    }

    public IReadOnlyList<SkillRevision> History(string name) => UnderLock(() =>
        AvailableHistory(name).Entries.Select(entry => entry.Summary).ToList().AsReadOnly());

    public SkillPreview PreviewRollback(string name, string revision) => UnderLock(() =>
    {
        var (snapshot, available) = AvailableHistory(name);
        var previous = available.SingleOrDefault(x => x.Revision == revision)
            ?? throw new InvalidOperationException("Select an available revision of this package.");
        var origin = previous.Origin;
        var item = new MarketItem(origin.Source, origin.Slug, name, Version: origin.Version);
        var preview = Review(previous.Markdown, origin.Sha256, ["SKILL.md"], [], item, rollback: true);
        if (preview.HistoryToken != snapshot.Token)
            throw new InvalidOperationException("The selected rollback changed during review.");
        return preview;
    });

    public InstalledSkill Rollback(SkillPreview preview) => Apply(preview, preview.IsUpdate, rollback: true);
}
