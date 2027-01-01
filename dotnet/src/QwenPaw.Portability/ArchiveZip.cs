using System.IO.Compression;
using System.Text.Json;

namespace QwenPaw.Portability;

public static partial class ProfileArchive
{
    private static Manifest Write(string root, string destination, Dictionary<string, string> owners,
        List<string> excluded, string? poolScope, CancellationToken token)
    {
        var members = new List<Member>();
        var directories = new List<string>();
        long total = 0;
        using var output = Transfer.Create(destination);
        Manifest manifest;
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Utf8))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories)
                         .Order(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                Transfer.ValidatePath(relative);
                var directory = Directory.Exists(path);
                if (!Allowed(relative, directory) || members.Count + directories.Count >= Transfer.MaxMembers)
                    throw new InvalidDataException($"Unexpected file in staged profile at {relative}.");
                if (directory)
                {
                    directories.Add(relative);
                    continue;
                }
                using var input = Transfer.Open(path);
                if (input.Length > FileLimit(relative) || (total += input.Length) > Transfer.MaxTotal)
                    throw new InvalidDataException("Profile exceeds transfer limits.");
                if (relative.StartsWith("workspaces/", StringComparison.Ordinal))
                {
                    if (RuntimeImage(input)) throw new InvalidDataException("A workspace contains a runtime executable.");
                    input.Position = 0;
                }
                var entry = zip.CreateEntry("data/" + relative, CompressionLevel.Fastest);
                using var stream = entry.Open();
                var sha = Transfer.Copy(input, stream, input.Length, token);
                members.Add(new Member(relative, input.Length, sha));
            }
            manifest = new Manifest(1, members.ToArray(), directories.ToArray(), owners,
                excluded.Order(StringComparer.Ordinal).ToArray(), SkillPoolTransfer.Bind(poolScope, members, owners));
            var data = JsonSerializer.SerializeToUtf8Bytes(manifest, Transfer.Json);
            if (data.Length > Transfer.MaxManifest) throw new InvalidDataException("Profile manifest exceeds 32 MiB.");
            using var index = zip.CreateEntry("manifest.json").Open();
            index.Write(data);
        }
        output.Flush(flushToDisk: true);
        return manifest;
    }

    private static Manifest Extract(ZipArchive zip, string root, CancellationToken token)
    {
        if (zip.Entries.Count is < 2 or > Transfer.MaxMembers + 1)
            throw new InvalidDataException("Unexpected profile entry count.");
        var metadata = zip.GetEntry("manifest.json") ?? throw new InvalidDataException("Missing profile manifest.");
        var manifest = JsonSerializer.Deserialize<Manifest>(Bytes(metadata, Transfer.MaxManifest, token), Transfer.Json);
        if (manifest is not { Version: 1 } || manifest.Files.Length + 1 != zip.Entries.Count ||
            manifest.Directories.Length + manifest.Files.Length > Transfer.MaxMembers ||
            manifest.Excluded.Any(s => string.IsNullOrEmpty(s) || s.Length > 2048 || s.Any(char.IsControl)))
            throw new InvalidDataException("Invalid profile manifest.");

        var declared = new Dictionary<string, Member>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new HashSet<string>(manifest.Directories, StringComparer.Ordinal);
        void Register(string path, bool directory)
        {
            Transfer.ValidatePath(path);
            if (!Allowed(path, directory) || !names.Add(path))
                throw new InvalidDataException("Unexpected or duplicate profile path.");
            var slash = path.LastIndexOf('/');
            if (slash >= 0 && !directories.Contains(path[..slash]))
                throw new InvalidDataException("Missing directory in profile manifest.");
        }

        long total = 0;
        foreach (var file in manifest.Files)
        {
            if (file is null || !Transfer.IsHash(file.Sha256) || file.Length < 0 ||
                file.Length > FileLimit(file.Path) ||
                (total += file.Length) > Transfer.MaxTotal)
                throw new InvalidDataException("Invalid member in profile manifest.");
            Register(file.Path, directory: false);
            declared.Add("data/" + file.Path, file);
        }
        foreach (var directory in manifest.Directories)
        {
            Register(directory, directory: true);
            Transfer.DirectoryPrivate(Path.Combine(root, directory));
        }
        SkillPoolTransfer.CheckBinding(manifest);
        foreach (var entry in zip.Entries)
        {
            token.ThrowIfCancellationRequested();
            CheckEntry(entry);
            if (entry == metadata) continue;
            if (!declared.Remove(entry.FullName, out var item) || item.Length != entry.Length)
                throw new InvalidDataException("Archive entries do not match the manifest.");
            if (item.Path.StartsWith("workspaces/", StringComparison.Ordinal))
            {
                using var preview = entry.Open();
                if (RuntimeImage(preview)) throw new InvalidDataException("A workspace contains a runtime executable.");
            }
            using var source = entry.Open();
            using var output = Transfer.Create(Path.Combine(root, item.Path));
            var hash = Transfer.Copy(source, output, item.Length, token);
            Transfer.RequireFingerprint(hash, item.Sha256);
        }
        if (declared.Count != 0) throw new InvalidDataException("Missing profile file.");
        return manifest;
    }

    internal static void CheckEntry(ZipArchiveEntry entry)
    {
        Transfer.ValidatePath(entry.FullName);
        var kind = (entry.ExternalAttributes >> 16) & 0xF000;
        if (kind is not (0 or 0x8000) ||
            (entry.ExternalAttributes & (int)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            entry.Length is < 0 or > Transfer.MaxFile || entry.IsEncrypted)
            throw new InvalidDataException("Only regular, unencrypted archive entries are supported.");
    }

    internal static byte[] Bytes(ZipArchiveEntry entry, int limit, CancellationToken token)
    {
        CheckEntry(entry);
        if (entry.Length > limit) throw new InvalidDataException("Manifest exceeds the size limit.");
        using var output = new MemoryStream((int)entry.Length);
        using var input = entry.Open();
        Transfer.Copy(input, output, entry.Length, token);
        return output.ToArray();
    }
}
