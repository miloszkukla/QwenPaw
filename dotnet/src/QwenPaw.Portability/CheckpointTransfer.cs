using System.IO.Compression;
using System.Text.Json;
using QwenPaw.Checkpoints;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

internal static class CheckpointTransfer
{
    private sealed record Checkpoint(string Scope, string Name, DateTimeOffset CreatedUtc, bool IsPreRestore,
        Dictionary<string, FileState> Files)
    {
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ConversationAnchor? Conversation { get; init; }
    }

    internal static int Validate(Stage stage, Dictionary<string, string> owners, string? destination,
        bool restrict, CancellationToken token, List<string>? excluded = null)
    {
        if (owners.Values.Distinct(StringComparer.Ordinal).Count() != owners.Count ||
            owners.Values.Any(key => !Transfer.IsHash(key)))
            throw new InvalidDataException("Invalid checkpoint owner map.");
        var storage = Path.Combine(stage.Content, "checkpoints");
        if (!Directory.Exists(storage)) return 0;
        var replacement = Path.Combine(stage.Scratch, "checkpoints");
        int count = 0;
        long total = 0;
        foreach (var path in Directory.EnumerateFiles(storage, "*", SearchOption.AllDirectories))
        {
            token.ThrowIfCancellationRequested();
            var parts = Path.GetRelativePath(storage, path).Split(Path.DirectorySeparatorChar);
            var agent = owners.SingleOrDefault(p => p.Value == parts[0]).Key;
            if (parts.Length != 3 || agent is null || parts[1] != Transfer.Hash(parts[0] + "/" + agent) ||
                !parts[2].EndsWith(".zip", StringComparison.Ordinal) || !Transfer.IsHash(parts[2][..^4]))
                throw new InvalidDataException("Checkpoint directory does not match the agent.");
            using var archive = ZipFile.OpenRead(path);
            var entry = archive.GetEntry("manifest.json") ?? throw new InvalidDataException("Missing checkpoint manifest.");
            var bytes = ProfileArchive.Bytes(entry, 16 * 1024 * 1024, token);
            var data = JsonSerializer.Deserialize<Checkpoint>(bytes, Transfer.Json);
            if (Transfer.Hash(bytes) != parts[2][..^4] || data?.Scope != parts[1] ||
                data.Files.Count + 1 != archive.Entries.Count || data.Files.Count > Transfer.MaxMembers)
                throw new InvalidDataException("Checkpoint manifest failed verification.");
            data.Conversation?.Validate();
            if (restrict) data = data with { Conversation = null };
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool runtime = false;
            foreach (var file in archive.Entries)
            {
                ProfileArchive.CheckEntry(file);
                if (!names.Add(file.FullName)) throw new InvalidDataException("Duplicate checkpoint entry.");
                if (file == entry) continue;
                if (!file.FullName.StartsWith("files/", StringComparison.Ordinal) ||
                    !data.Files.TryGetValue(file.FullName[6..], out var state) || state is null ||
                    state.Length != file.Length || state.Mode is { } mode && (mode & ~(UnixFileMode)0x1FF) != 0 ||
                    (total += file.Length) > Transfer.MaxTotal)
                    throw new InvalidDataException("Invalid checkpoint member.");
                foreach (var segment in file.FullName[6..].Split('/'))
                {
                    if (!ProfileArchive.Portable(segment)) runtime = true;
                    if (!WorkspaceService.IsSafePackageSegment(segment.TrimStart('.')) ||
                        segment is ".env" or ".git" or ".ssh" or ".qwenpaw" ||
                        segment.StartsWith(".env.", StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Checkpoint contains a private path.");
                }
                using (var preview = file.Open())
                    if (ProfileArchive.RuntimeImage(preview)) runtime = true;
                using var stream = file.Open();
                if (Transfer.Copy(stream, Stream.Null, state.Length, token) != state.Sha256)
                    throw new InvalidDataException("Checkpoint file failed verification.");
            }
            if (runtime)
            {
                if (excluded == null) throw new InvalidDataException("A checkpoint contains runtime files.");
                excluded.Add("checkpoints/" + string.Join('/', parts));
                archive.Dispose();
                File.Delete(path);
                continue;
            }
            if (destination is not null)
                Relocate(archive, data, replacement, agent, destination, restrict, token);
            count++;
        }
        if (destination is not null)
        {
            Directory.Delete(storage, recursive: true);
            if (Directory.Exists(replacement)) Directory.Move(replacement, storage);
        }
        return count;
    }

    private static void Relocate(ZipArchive original, Checkpoint data, string replacement, string agent,
        string destination, bool restrict, CancellationToken token)
    {
        // Checkpoint IDs hash a manifest whose scope binds the absolute workspace
        // location and the agent. Both IDs must change together after a move.
        var workspaceKey = Transfer.Hash(Transfer.Workspace(destination, agent));
        var scope = Transfer.Hash(workspaceKey + "/" + agent);
        if (restrict)
            foreach (var (name, state) in data.Files)
                data.Files[name] = state with { Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data with { Scope = scope });
        var path = Path.Combine(replacement, workspaceKey, scope, Transfer.Hash(bytes) + ".zip");
        using var output = Transfer.Create(path);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create);
        using (var stream = zip.CreateEntry("manifest.json").Open())
            stream.Write(bytes);
        foreach (var (relative, state) in data.Files)
        {
            using var stream = zip.CreateEntry("files/" + relative, CompressionLevel.Fastest).Open();
            using var file = original.GetEntry("files/" + relative)!.Open();
            Transfer.Copy(file, stream, state.Length, token);
        }
    }
}
