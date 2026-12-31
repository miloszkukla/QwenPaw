namespace QwenPaw.Creator;

public sealed partial class CreatorService
{
    private static void CheckText(string? value, int limit, string field, bool allowEmpty = false)
    {
        if (value == null || !allowEmpty && string.IsNullOrWhiteSpace(value) || value.Length > limit ||
            value.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            throw new ArgumentException($"Choose a valid {field} up to {limit} characters.");
    }

    private static void CheckContent(CreatorProject project, CreatorContent content)
    {
        CheckText(content.Name, 160, "name");
        CheckText(content.Goal, 16_000, "goal");
        CheckText(content.Script, 80_000, "script", allowEmpty: true);
        if (content.SelectedAssetIds == null || content.Timeline == null || content.Timeline.Length > 120 ||
            content.SelectedAssetIds.Length > 256 || content.SelectedAssetIds.Distinct().Count() != content.SelectedAssetIds.Length ||
            content.SelectedAssetIds.Any(id => !project.Assets.Any(x => x.Id == id)))
            throw new ArgumentException("Choose up to 256 unique project assets and at most 120 shots.");
        int duration = 0;
        foreach (var clip in content.Timeline)
        {
            if (clip == null || clip.DurationMs is < 100 or > 600_000 || clip.StartMs is < 0 or > 86_400_000 ||
                clip.AudioStartMs is < 0 or > 86_400_000 || clip.AudioAssetId == null && clip.AudioStartMs != 0 ||
                clip.Mute && clip.AudioAssetId != null)
                throw new ArgumentException("Choose valid media offsets, duration and audio settings for every shot.");
            var source = project.Assets.SingleOrDefault(x => x.Id == clip.AssetId);
            if (source?.Kind is not (CreatorAssetKind.Image or CreatorAssetKind.Video) ||
                source.Kind == CreatorAssetKind.Image && clip.StartMs > 0)
                throw new ArgumentException("Each shot requires a project image or video. Only videos can be trimmed.");
            if (clip.AudioAssetId != null && !project.Assets.Any(x => x.Id == clip.AudioAssetId && x.Kind == CreatorAssetKind.Audio))
                throw new ArgumentException("Choose a project audio asset for this shot.");
            if (clip.Caption != null) CheckText(clip.Caption, 1200, "caption", true);
            if (clip.Shot != null) CheckText(clip.Shot, 1200, "shot description", true);
            duration += clip.DurationMs;
        }
        if (duration > 3_600_000)
            throw new ArgumentException("A timeline may contain at most one hour of material.");
    }

    private static void CheckVersion(CreatorProject project, int? expected)
    {
        if (expected != null && expected != project.Version)
            throw new InvalidOperationException("The selected Creator version is out of date.");
    }

    private static CreatorContent Edit(CreatorProject project, CreatorContent before, CreatorEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        var after = before with
        {
            Script = edit.Script ?? before.Script,
            Timeline = edit.Timeline?.ToArray() ?? before.Timeline,
            Goal = edit.Goal?.Trim() ?? before.Goal,
            Name = edit.Name?.Trim() ?? before.Name
        };
        CheckContent(project, after);
        if (after.Name == before.Name && after.Goal == before.Goal && after.Script == before.Script &&
            after.Timeline.SequenceEqual(before.Timeline))
            throw new ArgumentException("The edit contains no changes.");
        return after;
    }

    public async Task<CreatorProject> SelectAsync(string projectId, IReadOnlyList<string> assetIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetIds);
        var ids = assetIds.ToArray();
        var loaded = await LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (loaded.Project.SelectedAssetIds.SequenceEqual(ids))
            return loaded.Project;
        return await PublishAsync(loaded, loaded.Project.Content with { SelectedAssetIds = ids },
            "Changed asset selection", null, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Apply a direct user edit. Agent-authored changes go through ProposeAsync instead.</summary>
    public async Task<CreatorProject> ApplyAsync(string projectId, CreatorEdit edit,
        int? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        CheckVersion(loaded.Project, expectedVersion);
        return await PublishAsync(loaded, Edit(loaded.Project, loaded.Project.Content, edit),
            "Edited project", null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CreatorProject> ProposeAsync(string projectId, string summary, CreatorEdit edit,
        int? expectedVersion = null, CancellationToken cancellationToken = default)
    {
        CheckText(summary, 1200, "change summary");
        var loaded = await LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        var project = loaded.Project;
        CheckVersion(project, expectedVersion);
        var after = Edit(project, project.Content, edit);
        var permitted = project.SelectedAssetIds.Concat(UsedIds(project.Timeline)).ToHashSet(StringComparer.Ordinal);
        if (UsedIds(after.Timeline).Any(id => !permitted.Contains(id)))
            throw new UnauthorizedAccessException("An agent may reference selected assets and existing timeline sources only.");
        if (project.Proposals.Count(x => x.Status == CreatorDecision.Pending) >= 24)
            throw new InvalidOperationException("Review existing proposals before adding another.");
        var proposal = new CreatorProposal(NewId(), summary.Trim(), project.Version,
            edit with { Timeline = edit.Timeline == null ? null : after.Timeline }, CreatorDecision.Pending, DateTimeOffset.UtcNow);
        return await SaveAsync(loaded with { Project = project with { Proposals = [.. project.Proposals, proposal] } },
            cancellationToken).ConfigureAwait(false);
    }

    private static IEnumerable<string> UsedIds(IEnumerable<CreatorClip> clips)
    {
        foreach (var shot in clips)
        {
            yield return shot.AssetId;
            if (shot.AudioAssetId != null) yield return shot.AudioAssetId;
        }
    }

    private static CreatorProposal FindProposal(CreatorProject project, string id) =>
        project.Proposals.SingleOrDefault(x => x.Id == id) ?? throw new ArgumentException("Unknown proposal.");

    public async Task<CreatorReview> GetReviewAsync(string projectId, string proposalId,
        CancellationToken cancellationToken = default)
    {
        var project = await GetAsync(projectId, cancellationToken).ConfigureAwait(false);
        var proposal = FindProposal(project, proposalId);
        var before = await ReadRevisionAsync(project, proposal.BaseVersion, cancellationToken).ConfigureAwait(false);
        return new(proposal, before, Edit(project, before, proposal.Edit));
    }

    public async Task<CreatorProject> ReviewAsync(string projectId, string proposalId, bool keep,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        var project = loaded.Project;
        var proposal = FindProposal(project, proposalId);
        if (proposal.Status != CreatorDecision.Pending)
            throw new InvalidOperationException("This proposal is no longer pending.");
        CheckVersion(project, proposal.BaseVersion);
        var decided = proposal with
        {
            Status = keep ? CreatorDecision.Kept : CreatorDecision.Rejected,
            ReviewedAt = DateTimeOffset.UtcNow,
            AppliedVersion = keep ? project.Version + 1 : null
        };
        loaded = loaded with { Project = project with
        {
            Proposals = project.Proposals.Select(p => p.Id == proposalId ? decided : p).ToArray()
        } };
        if (!keep) return await SaveAsync(loaded, cancellationToken).ConfigureAwait(false);
        return await PublishAsync(loaded, Edit(project, project.Content, proposal.Edit), proposal.Summary,
            null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<CreatorProject> RollbackAsync(string projectId, int version,
        CancellationToken cancellationToken = default)
    {
        var loaded = await LoadAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (version == loaded.Project.Version)
            throw new ArgumentException("Choose an earlier project version.");
        var previous = await ReadRevisionAsync(loaded.Project, version, cancellationToken).ConfigureAwait(false);
        return await PublishAsync(loaded, previous, $"Restored version {version}", version, cancellationToken).ConfigureAwait(false);
    }
}
