using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.Market;

/// <summary>Owner-reviewed local skill catalog. The catalog is never an agent workspace.</summary>
public sealed partial class SkillPool
{
    private readonly string profile;
    private readonly string scope;
    private readonly WorkspaceService storage;
    private readonly SkillMarket market;

    public SkillPool(string profileRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileRoot);
        profile = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileRoot));
        if (profile == Path.GetPathRoot(profile) || profile.StartsWith("//", StringComparison.Ordinal) ||
            profile.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("Choose a local profile directory.", nameof(profileRoot));
        scope = SkillMarket.PoolDigest(OperatingSystem.IsWindows() ? profile.ToUpperInvariant() : profile);
        storage = new WorkspaceService(Path.Combine(profile, ".qwenpaw", "skill-pool-v1"));
        market = new SkillMarket(storage);
    }

    public IReadOnlyList<InstalledSkill> List(string query = "") =>
        market.PoolLock(() => market.ListInstalled(query).Where(x => !x.BuiltIn)
            .Select(CatalogItem).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList().AsReadOnly());

    private static InstalledSkill CatalogItem(InstalledSkill item) =>
        IsBundledName(item.Name) ? item with { BuiltIn = true, Source = "builtin" } : item;

    public SkillPoolReview Inspect(string name) => market.PoolLock(() =>
    {
        var current = market.PreviewRemoval(name);
        if (current.Installed.Source != "local" || current.Installed.Enabled)
            throw new InvalidOperationException("The pool requires a disabled local package.");
        var scan = SkillMarket.ScanMarkdown(current.Markdown);
        var fingerprint = Stamp(new
        {
            Version = 1, Scope = scope, Action = "published", current.Installed,
            current.HistoryToken, Text = SkillMarket.PoolDigest(current.Markdown), Scan = scan
        });
        return new SkillPoolReview(scope, null, current, scan, current.Installed.Revision, fingerprint,
            IsBundledName(name), null);
    });

    /// <summary>An omitted revision is create-only. For edits, pass the review revision from Inspect.</summary>
    public SkillPoolReview PreviewSave(string markdown, string? expectedRevision = null) =>
        market.PoolLock(() => Draft(market.PreviewMarkdown(markdown), expectedRevision));

    public SkillPoolReview PreviewArchive(byte[] zip, string? expectedRevision = null) =>
        market.PoolLock(() => Draft(market.PreviewArchive(zip), expectedRevision));

    public IReadOnlyList<SkillRevision> History(string name) => market.History(name);

    public SkillPoolReview PreviewRollback(string name, string revision, string? expectedRevision = null) =>
        market.PoolLock(() => Draft(market.PreviewRollback(name, revision), expectedRevision,
            builtIn: IsBundledName(name)));

    /// <summary>Copy instructions only from the deliberately selected owner workspace.</summary>
    public SkillPoolReview PreviewUpload(SkillPoolTarget source, string name, string? expectedRevision = null)
    {
        ValidateTarget(source);
        return market.PoolLock(() =>
        {
            var owner = new SkillMarket(source.Workspace);
            return owner.PoolLock(() =>
            {
                var (text, stamp) = UploadSource(source, owner, name);
                var draft = market.PreviewMarkdown(text);
                if (draft.Name != name)
                    throw new InvalidOperationException("The selected skill and its declared name differ.");
                return Draft(draft, expectedRevision, upload: new PoolUpload(source, stamp));
            });
        });
    }

    private SkillPoolReview Draft(SkillPreview draft, string? expectedRevision, bool builtIn = false,
        PoolUpload? upload = null)
    {
        if (draft.ExpectedRevision != expectedRevision)
            throw new InvalidOperationException("The pool entry changed or already exists. Review the current revision.");
        if (draft.Source != "local" || IsBundledName(draft.Name) != builtIn)
            throw new InvalidOperationException("Packaged skill names are reserved for built-in updates.");
        var revision = SkillMarket.PoolRevision(draft);
        var fingerprint = Stamp(new
        {
            Version = 1, Scope = scope, Action = draft.IsRollback ? "rollback" : upload != null ? "upload" :
                builtIn ? "bundled" : "save",
            Revision = revision, draft.ExpectedRevision, draft.HistoryToken, draft.Files, draft.Scan, draft.Warnings,
            Supplier = upload?.Stamp
        });
        return new SkillPoolReview(scope, draft, null, draft.Scan, revision, fingerprint, builtIn, upload);
    }

    public InstalledSkill Save(SkillPoolReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Scope != scope || review.Change is not { } draft || review.Scan.Blocked)
            throw new InvalidOperationException("Review an unblocked proposal for this profile before saving.");
        return market.PoolLock(() =>
        {
            if (review.Upload is not { } upload)
                return Commit();
            var owner = new SkillMarket(upload.Target.Workspace);
            return owner.PoolLock(() =>
            {
                var (_, stamp) = UploadSource(upload.Target, owner, draft.Name);
                if (stamp != upload.Stamp)
                    throw new InvalidOperationException("The source workspace changed. Review the upload again.");
                return Commit();
            });
        });

        InstalledSkill Commit()
        {
            if (draft.IsRollback)
                return CatalogItem(market.Rollback(draft));
            if (review.Revision == review.ExpectedRevision)
            {
                var current = market.PreviewRemoval(review.Name);
                if (current.Installed.Revision != review.Revision || current.HistoryToken != draft.HistoryToken ||
                    current.Markdown != draft.Markdown || current.Installed.Enabled)
                    throw new InvalidOperationException("Review the current pool entry again.");
                return CatalogItem(current.Installed);
            }
            return CatalogItem(draft.IsUpdate ? market.Update(draft) : market.Install(draft));
        }
    }

    /// <summary>Remove just the reviewed catalog entry. Existing agent copies remain independent.</summary>
    public void Remove(SkillPoolReview inspected)
    {
        market.PoolLock(() =>
        {
            RequireCurrent(inspected);
            market.Uninstall(inspected.Current!);
            return true;
        });
    }

    private void RequireCurrent(SkillPoolReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Scope != scope || review.Current == null || Inspect(review.Name).Fingerprint != review.Fingerprint)
            throw new InvalidOperationException("Inspect the current published pool revision first.");
    }

    private static (string Text, string Stamp) UploadSource(SkillPoolTarget source, SkillMarket owner, string name)
    {
        RequireWorkspace(source.Workspace);
        var current = owner.ListInstalled(name).SingleOrDefault(x => x.Name == name);
        if (current == null || current.Modified || current.BuiltIn)
            throw new InvalidOperationException("Select an available, unmodified workspace skill.");
        var text = source.Workspace.ReadSkill(name);
        var token = current.Managed ? owner.PoolHistoryToken(name, current.Revision) : null;
        return (text, Stamp(new { source.AgentId, Current = current, Text = SkillMarket.PoolDigest(text), History = token }));
    }

    private static string Stamp(object receipt) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(receipt)));

    private void ValidateTarget(SkillPoolTarget target)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(target.Workspace);
        var id = target.AgentId;
        if (string.IsNullOrEmpty(id) || id.Length > 63 || !char.IsAsciiLetterOrDigit(id[0]) ||
            !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            throw new ArgumentException("Select a valid agent ID.");
        var expected = Path.Combine(profile, "workspaces", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!expected.Equals(target.Workspace.Root, comparison))
            throw new UnauthorizedAccessException("The selected workspace does not belong to this agent and profile.");
    }

    private static void RequireWorkspace(WorkspaceService workspace)
    {
        var root = new DirectoryInfo(workspace.Root);
        if (!root.Exists)
            throw new DirectoryNotFoundException("The selected agent workspace is no longer available.");
        for (var directory = root; directory != null; directory = directory.Parent)
        {
            if (OperatingSystem.IsMacOS() && directory.FullName is "/tmp" or "/var")
                continue;
            if (directory.LinkTarget != null || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new UnauthorizedAccessException("Linked skill workspaces are not supported.");
        }
    }
}
