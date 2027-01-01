using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

internal sealed record PoolBinding(string Scope, string Fingerprint);
internal sealed record PoolInventory(string Scope, int Skills, int Revisions);

internal static partial class SkillPoolTransfer
{
    internal const string Area = ".qwenpaw/skill-pool-v1";
    private const string HistoryArea = Area + "/.qwenpaw/market-v1";

    // Match SkillMarket's private history identity, including its Windows path normalization.
    internal static string Scope(string profile)
    {
        var path = Path.Combine(profile, ".qwenpaw", "skill-pool-v1");
        return Digest(OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path);
    }

    private static string Digest(string value) => Transfer.Hash(value).ToUpperInvariant();
    private static bool IsDigest(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigitUpper);

    internal static bool Collect(string root, Snapshot snapshot, CancellationToken token)
    {
        var owner = Path.Combine(root, ".qwenpaw");
        Transfer.CheckLink(owner);
        if (!Directory.Exists(owner)) return false;
        var path = Path.Combine(root, Area);
        Transfer.CheckLink(path);
        if (File.Exists(path)) throw new InvalidDataException("A shared skill pool must be a directory.");
        if (!Directory.Exists(path)) return false;
        snapshot.Include(".qwenpaw", directory: true);
        snapshot.Tree(Area, (relative, directory) =>
        {
            if (Allowed(relative.Split('/'), directory)) return true;
            if (relative.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                relative.EndsWith("/SKILL.md", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected file in the shared skill catalog.");
            return false;
        }, token);
        if (Directory.EnumerateFileSystemEntries(owner).Any(p => Path.GetFileName(p) != "skill-pool-v1"))
            snapshot.Excluded.Add(".qwenpaw (other private files)");
        return true;
    }

    private static bool SkillName(string name) =>
        name is { Length: >= 1 and <= 96 } && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') && WorkspaceService.IsSafePackageSegment(name);

    internal static bool Allowed(string[] parts, bool directory) => parts switch
    {
        [".qwenpaw"] or [".qwenpaw", "skill-pool-v1"] => directory,
        [".qwenpaw", "skill-pool-v1", "skill.json"] => !directory,
        [".qwenpaw", "skill-pool-v1", "skills" or ".qwenpaw"] => directory,
        [".qwenpaw", "skill-pool-v1", "skills", var name] => directory && SkillName(name),
        [".qwenpaw", "skill-pool-v1", "skills", var name, "SKILL.md"] => !directory && SkillName(name),
        [".qwenpaw", "skill-pool-v1", ".qwenpaw", "market-v1"] => directory,
        [".qwenpaw", "skill-pool-v1", ".qwenpaw", "market-v1", var file] =>
            !directory && file.EndsWith(".json", StringComparison.Ordinal) && IsDigest(file[..^5]),
        _ => false
    };

    internal static long FileLimit(string path) => path switch
    {
        Area + "/skill.json" => 1024 * 1024,
        _ when path.StartsWith(HistoryArea + "/", StringComparison.Ordinal) => 8 * 1024 * 1024,
        _ => 256 * 1024
    };

    // Bind the catalog as a unit to the profile inventory. This detects a mixed snapshot,
    // but only an independently recorded ZIP digest authenticates its source.
    internal static PoolBinding? Bind(string? scope, IEnumerable<Member> files, Dictionary<string, string> owners)
    {
        if (scope == null) return null;
        if (!IsDigest(scope)) throw new InvalidDataException("Invalid shared skill scope.");
        var identity = new
        {
            Scope = scope,
            Owners = owners.OrderBy(pair => pair.Key, StringComparer.Ordinal),
            Files = files.Where(f => f.Path.StartsWith(Area + "/", StringComparison.Ordinal))
                .OrderBy(f => f.Path, StringComparer.Ordinal)
        };
        return new(scope, Transfer.Hash(JsonSerializer.SerializeToUtf8Bytes(identity)));
    }

    internal static void CheckBinding(Manifest manifest)
    {
        bool declared = manifest.SharedPool != null;
        if (manifest.Directories.Contains(".qwenpaw") != declared || manifest.Directories.Contains(Area) != declared ||
            manifest.SharedPool != Bind(manifest.SharedPool?.Scope, manifest.Files, manifest.CheckpointRoots))
            throw new InvalidDataException("Shared skill files do not match this profile's catalog.");
    }
}
