using System.IO.Compression;
using System.Text;
using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

/// <summary>Portable, private ZIP snapshots of native managed profile state.</summary>
public static partial class ProfileArchive
{
    private const long ArchiveLimit = Transfer.MaxTotal + 128L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static ArchiveReport Export(string profileRoot, string archivePath, CancellationToken cancellationToken = default) =>
        ExportCore(profileRoot, archivePath, null, cancellationToken);

    public static ArchiveReport ExportAgents(string profileRoot, string archivePath, IReadOnlyCollection<string> agentIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agentIds);
        var selected = agentIds.ToHashSet(StringComparer.Ordinal);
        if (selected.Count == 0 || selected.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException("Select at least one agent.", nameof(agentIds));
        return ExportCore(profileRoot, archivePath, selected, cancellationToken);
    }

    private static ArchiveReport ExportCore(string profileRoot, string archivePath, HashSet<string>? selected,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var source = Transfer.Root(profileRoot);
        var destination = Transfer.Destination(archivePath, source);
        using var stage = new Stage(destination);
        var snapshot = Collect(source, selected, cancellationToken);
        snapshot.Capture(stage.Content, cancellationToken, native: true);
        var state = NativeState.Validate(stage, restrict: false, cancellationToken, selected, snapshot.Excluded);
        var scope = Directory.Exists(Path.Combine(stage.Content, SkillPoolTransfer.Area)) ? SkillPoolTransfer.Scope(source) : null;
        var pool = SkillPoolTransfer.Validate(stage, scope, null, cancellationToken);
        var roots = state.Agents.ToDictionary(id => id, id => Transfer.Hash(Transfer.Workspace(source, id)));
        CheckOwners(stage.Content, roots, snapshot.Excluded);
        var checkpoints = CheckpointTransfer.Validate(stage, roots, null, false, cancellationToken, snapshot.Excluded);
        var output = Path.Combine(stage.Scratch, "archive.zip");
        var manifest = Write(stage.Content, output, roots, snapshot.Excluded, pool?.Scope, cancellationToken);
        string digest;
        using (var file = Transfer.Open(output))
            digest = Digest(file, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        File.Move(output, destination);
        return Report(digest, manifest, state, checkpoints, pool);
    }

    public static ArchiveReport Verify(string archivePath, CancellationToken cancellationToken = default) =>
        Read(archivePath, null, null, cancellationToken);

    public static ArchiveReport Restore(string archivePath, string destinationRoot, string? trustedSha256 = null,
        CancellationToken cancellationToken = default) =>
        Read(archivePath, Transfer.Destination(destinationRoot), trustedSha256, cancellationToken);

    private static ArchiveReport Read(string path, string? destination, string? trustedSha256, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var stage = new Stage(destination);
        // Verify and consume the same private snapshot, even if the source archive
        // is concurrently replaced between the digest check and ZIP extraction.
        var archive = Path.Combine(stage.Scratch, "input.zip");
        string digest;
        using (var input = Transfer.Open(Path.GetFullPath(path)))
        using (var output = Transfer.Create(archive))
            digest = Transfer.Copy(input, output, input.Length, token, ArchiveLimit);
        if (trustedSha256 is not null) Transfer.RequireFingerprint(digest, trustedSha256);
        Manifest manifest;
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Read, Utf8))
            manifest = Extract(zip, stage.Content, token);
        File.Delete(archive);
        var restrict = destination is not null && trustedSha256 is null;
        var state = NativeState.Validate(stage, restrict, token);
        if (!state.Agents.Order(StringComparer.Ordinal).SequenceEqual(manifest.CheckpointRoots.Keys.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Profile ownership does not match the manifest.");
        var pool = SkillPoolTransfer.Validate(stage, manifest.SharedPool?.Scope, destination, token);
        CheckOwners(stage.Content, manifest.CheckpointRoots, null);
        var checkpoints = CheckpointTransfer.Validate(stage, manifest.CheckpointRoots, destination, restrict, token);
        token.ThrowIfCancellationRequested();
        if (destination is not null) stage.Publish(destination);
        return Report(digest, manifest, state, checkpoints, pool);
    }

    private static ArchiveReport Report(string digest, Manifest manifest, NativeState state, int checkpoints,
        PoolInventory? pool) =>
        new(digest, manifest.Files.Length, manifest.Files.Sum(m => m.Length), state.Agents.Length, state.Chats,
            state.Jobs, checkpoints, manifest.Excluded)
        {
            CreatorProjects = state.Inventory.CreatorProjects,
            DataSets = state.Inventory.DataSets,
            AnalysisResults = state.Inventory.AnalysisResults,
            Loops = state.Inventory.Loops,
            KanbanCards = state.Inventory.KanbanCards,
            SharedSkills = pool?.Skills ?? 0,
            SharedSkillRevisions = pool?.Revisions ?? 0
        };

    private static string Digest(Stream stream, CancellationToken token) =>
        Transfer.Copy(stream, Stream.Null, stream.Length, token, ArchiveLimit);

    private static Snapshot Collect(string root, HashSet<string>? selected, CancellationToken token)
    {
        var snapshot = new Snapshot(root);
        snapshot.Database("qwenpaw.db");
        if (selected == null) snapshot.Database("inbox.db");
        else if (File.Exists(Path.Combine(root, "inbox.db"))) snapshot.Excluded.Add("inbox.db");
        snapshot.Optional("jobs.json");
        var owners = selected?.Select(Transfer.Hash).ToHashSet(StringComparer.Ordinal);
        var scopes = selected?.Select(id => Transfer.Hash(Transfer.Workspace(root, id))).ToHashSet(StringComparer.Ordinal);
        bool Included(string path, bool directory)
        {
            if (!Allowed(path, directory)) return false;
            if (!directory && path.StartsWith("workspaces/", StringComparison.Ordinal) &&
                RuntimeImage(Path.Combine(root, path))) return false;
            if (owners == null) return true;
            var parts = path.Split('/');
            return parts[0] switch
            {
                "checkpoints" => scopes!.Contains(parts[1]),
                "analysis" => owners.Contains(parts[1][6..]),
                _ => owners.Contains(parts[1])
            };
        }
        foreach (var area in new[] { "workspaces", "checkpoints", "creator", "analysis" })
            snapshot.Tree(area, Included, token);
        bool pool = selected == null && SkillPoolTransfer.Collect(root, snapshot, token);
        foreach (var path in Directory.EnumerateFileSystemEntries(root))
        {
            var name = Path.GetFileName(path);
            if (pool && name == ".qwenpaw") continue;
            if (name is "qwenpaw.db" or "qwenpaw.db-wal" or "qwenpaw.db-shm" or "inbox.db" or "inbox.db-wal" or
                "inbox.db-shm" or "workspaces" or "checkpoints" or "creator" or "analysis" or "jobs.json" or "jobs.json.lock" or "locks" ||
                name.StartsWith("inbox-worker-", StringComparison.Ordinal))
                continue;
            snapshot.Excluded.Add(name);
        }
        return snapshot;
    }

    private static bool Allowed(string path, bool directory)
    {
        var parts = path.Split('/');
        if (parts[0] == ".qwenpaw") return SkillPoolTransfer.Allowed(parts, directory);
        if (parts.Length == 1)
            return directory ? path is "workspaces" or "checkpoints" or "creator" or "analysis" : path is "qwenpaw.db" or "inbox.db" or "jobs.json";
        if (parts[0] == "creator") return CreatorPath(parts, directory);
        if (parts[0] == "analysis") return AnalysisPath(parts, directory);
        if (!Transfer.IsHash(parts[1])) return false;
        if (parts[0] == "checkpoints")
            return directory ? parts.Length is 2 or 3 && parts.Skip(1).All(Transfer.IsHash) :
                parts.Length == 4 && Transfer.IsHash(parts[2]) && parts[3].EndsWith(".zip", StringComparison.Ordinal) &&
                Transfer.IsHash(parts[3][..^4]);
        if (parts[0] != "workspaces") return false;
        if (parts.Length == 2) return directory;
        if (parts[2] == "skill.json") return parts.Length == 3 && !directory;
        if (parts[2] == ".qwenpaw")
            return directory ? parts.Length == 3 : parts.Length == 4 && parts[3] == "projects.json";
        if (parts[2] == "skills")
        {
            if (parts.Length == 3) return directory;
            return WorkspaceService.IsSafePackageSegment(parts[3]) &&
                (directory ? parts.Length == 4 : parts.Length == 5 && parts[4] == "SKILL.md");
        }
        return parts.Skip(2).All(segment => WorkspaceService.IsSafePackageSegment(segment) && Portable(segment));
    }

    private static void CheckOwners(string root, Dictionary<string, string> owners, List<string>? excluded)
    {
        foreach (var name in new[] { "workspaces", "checkpoints", "creator", "analysis" })
        {
            var path = Path.Combine(root, name);
            if (!Directory.Exists(path)) continue;
            var expected = name switch
            {
                "checkpoints" => owners.Values.ToHashSet(),
                "analysis" => owners.Keys.Select(id => "agent-" + Transfer.Hash(id)).ToHashSet(),
                _ => owners.Keys.Select(Transfer.Hash).ToHashSet()
            };
            foreach (var folder in Directory.EnumerateDirectories(path))
            {
                if (expected.Contains(Path.GetFileName(folder))) continue;
                if (excluded is null) throw new InvalidDataException("Unowned workspace or checkpoint.");
                excluded.Add(name + "/" + Path.GetFileName(folder));
                Directory.Delete(folder, recursive: true);
            }
        }
        File.Delete(Path.Combine(root, "jobs.json.lock"));
    }
}
