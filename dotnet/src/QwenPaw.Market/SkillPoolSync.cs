using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.Market;

public sealed partial class SkillPool
{
    public const int MaximumTargets = 64;

    public SkillPoolSync PreviewSync(SkillPoolReview source, IEnumerable<SkillPoolTarget> targets,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(targets);
        token.ThrowIfCancellationRequested();
        var selected = new List<SkillPoolTarget>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            token.ThrowIfCancellationRequested();
            ValidateTarget(target);
            if (selected.Count == MaximumTargets || !ids.Add(target.AgentId))
                throw new ArgumentException("Choose up to 64 distinct agents for one review.", nameof(targets));
            selected.Add(target);
        }
        if (selected.Count == 0)
            throw new ArgumentException("Choose at least one agent.", nameof(targets));

        return market.PoolLock(() =>
        {
            RequireCurrent(source);
            if (source.Scan.Blocked)
                throw new InvalidOperationException("The selected skill is blocked by the scanner.");
            var plans = new List<PoolDestination>();
            foreach (var target in selected)
            {
                token.ThrowIfCancellationRequested();
                var owner = new SkillMarket(target.Workspace);
                try { plans.Add(owner.PoolLock(() => CheckTarget(source, target, owner))); }
                catch (Exception ex) when (Unavailable(ex))
                {
                    var failed = Failed(target);
                    plans.Add(new(target, failed, Stamp(failed), null));
                }
            }
            token.ThrowIfCancellationRequested();
            var fingerprint = Stamp(new
            {
                Version = 1, Source = source.Fingerprint,
                Targets = plans.OrderBy(x => x.Target.AgentId, StringComparer.Ordinal).Select(x => x.Stamp)
            });
            return new SkillPoolSync(source, plans.ToArray(), fingerprint);
        });
    }

    /// <summary>Apply only the changes and revisions in the supplied review. No target is enabled.</summary>
    public IReadOnlyList<SkillPoolResult> Sync(SkillPoolSync review, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        token.ThrowIfCancellationRequested();
        return market.PoolLock(() =>
        {
            RequireCurrent(review.Source);
            var results = new List<SkillPoolResult>();
            foreach (var plan in review.Destinations)
            {
                token.ThrowIfCancellationRequested();
                ValidateTarget(plan.Target);
                var owner = new SkillMarket(plan.Target.Workspace);
                try
                {
                    results.Add(owner.PoolLock(() =>
                    {
                        token.ThrowIfCancellationRequested();
                        var actual = CheckTarget(review.Source, plan.Target, owner);
                        if (actual.Stamp != plan.Stamp)
                            return actual.Result with
                            {
                                Status = SkillPoolStatus.Stale,
                                Message = "The workspace changed after review. Review it again."
                            };
                        if (plan.Change is not { } draft)
                            return plan.Result;
                        token.ThrowIfCancellationRequested();
                        var saved = draft.IsUpdate ? owner.Update(draft) : owner.Install(draft);
                        return new SkillPoolResult(plan.Target.AgentId,
                            draft.IsUpdate ? SkillPoolStatus.Updated : SkillPoolStatus.Installed,
                            "Disabled until the owner reviews this copy.", saved.Revision, saved.Enabled);
                    }));
                }
                catch (Exception ex) when (Unavailable(ex)) { results.Add(Failed(plan.Target)); }
            }
            return results.AsReadOnly();
        });
    }

    private PoolDestination CheckTarget(SkillPoolReview source, SkillPoolTarget target, SkillMarket owner)
    {
        var workspace = target.Workspace;
        RequireWorkspace(workspace);
        string? text = null;
        string? history = null;
        InstalledSkill? current = null;
        if (workspace.IsProtected("skill.json") || workspace.IsProtected($"skills/{source.Name}/SKILL.md"))
            return Result(SkillPoolStatus.Conflict, "Workspace rules protect this skill or its manifest.");

        current = owner.ListInstalled(source.Name).SingleOrDefault(x =>
            x.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase));
        if (current != null)
        {
            text = SkillMarket.PoolDigest(workspace.ReadSkill(current.Name));
            if (current.Modified)
                return Result(SkillPoolStatus.Conflict, "The agent copy has local changes.");
            if (!current.Managed || current.BuiltIn || current.Source != "local" || current.Name != source.Name ||
                current.Sha256 != Envelope(current.Name, current.Version, text))
                return Result(SkillPoolStatus.Conflict, "A different local skill or package owns this name.");
            history = owner.PoolHistoryToken(current.Name, current.Revision);
            if (text == SkillMarket.PoolDigest(source.Markdown) && current.Version == source.Version)
                return Result(SkillPoolStatus.Unchanged, "The agent already has these instructions.");
            if (SkillMarket.OlderPoolVersion(source.Version, current.Version))
                return Result(SkillPoolStatus.Conflict, "The agent copy has a newer version.");
        }
        else if (Occupied(workspace, source.Name))
        {
            return Result(SkillPoolStatus.Conflict, "An existing skill directory or entry needs local review.");
        }

        var digest = Envelope(source.Name, source.Version, SkillMarket.PoolDigest(source.Markdown));
        var change = owner.PoolPackage(source.Markdown, digest);
        if (change.Scan.Blocked || change.Name != source.Name || change.Version != source.Version ||
            change.ExpectedRevision != current?.Revision)
            throw new InvalidOperationException("The package identity changed during review.");
        history = change.HistoryToken;
        if (current == null)
            return Result(SkillPoolStatus.Install, "Install a disabled copy for owner review.", change);
        var message = current.Version == source.Version
            ? "Instructions changed without a version change. Replace the copy and disable it for review."
            : "Replace the unmodified pool copy and disable it for review.";
        return Result(SkillPoolStatus.Update, message, change);

        PoolDestination Result(SkillPoolStatus status, string message, SkillPreview? draft = null)
        {
            var row = new SkillPoolResult(target.AgentId, status, message, current?.Revision, current?.Enabled ?? false);
            var stamp = Stamp(new
            {
                Row = row, Current = current, Text = text, History = history, Package = draft?.Sha256,
                Expected = draft?.ExpectedRevision
            });
            return new(target, row, stamp, draft);
        }
    }

    // The local package hash includes the originating profile. A matching name or even
    // identical text from an unrelated installation is never enough to permit an update.
    private string Envelope(string name, string version, string digest) =>
        Stamp(new { Format = "skill-pool-v1", Profile = scope, Name = name, Version = version, Text = digest });

    private static bool Occupied(WorkspaceService workspace, string name)
    {
        if (workspace.GetSkillOrigin(name) != null)
            return true;
        var folder = new DirectoryInfo(Path.Combine(workspace.Root, "skills"));
        if (folder.LinkTarget != null || folder.Exists && folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new UnauthorizedAccessException("Linked skill directories cannot be selected.");
        if (!folder.Exists) return File.Exists(folder.FullName);
        int scanned = 0, directories = 0;
        foreach (var item in folder.EnumerateFileSystemInfos())
        {
            if (++scanned > 2048 || item.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                item is DirectoryInfo && ++directories >= 256)
                return true;
        }
        return false;
    }

    private static bool Unavailable(Exception error) => error is InvalidOperationException or UnauthorizedAccessException or
        IOException or InvalidDataException or ArgumentException or JsonException or TimeoutException or OverflowException;

    private static SkillPoolResult Failed(SkillPoolTarget target) =>
        new(target.AgentId, SkillPoolStatus.Failed, "Could not verify or update this workspace. Review it separately.", null, false);
}
