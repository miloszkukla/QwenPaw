using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Local;

internal static class RuntimeArchive
{
    internal static async Task ExtractAsync(RuntimeRelease release, string archive, string directory, CancellationToken token)
    {
        if (Directory.Exists(directory))
            throw new IOException("The runtime staging directory must be new.");
        Directory.CreateDirectory(directory);
        await using var file = File.OpenRead(archive);
        if (release.Archive.EndsWith(".zip", StringComparison.Ordinal))
            await ExtractZipAsync(file, directory, release.IsPiccolo, token).ConfigureAwait(false);
        else
            await ExtractTarAsync(file, directory, release.IsPiccolo, token).ConfigureAwait(false);
        if (!await VerifyAsync(release, directory, token).ConfigureAwait(false))
            throw new InvalidDataException("The installed llama.cpp bundle does not match the pinned release.");
    }

    private static async Task ExtractZipAsync(Stream stream, string directory, bool piccolo, CancellationToken token)
    {
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = FileName(entry.FullName);
            if (!Wanted(name, piccolo))
            {
                if (piccolo)
                    throw new InvalidDataException("Unexpected file in the Piccolo runtime.");
                continue;
            }
            // Windows archives are flat. Write a new regular file, ignoring all stored attributes.
            await using var input = await entry.OpenAsync(token).ConfigureAwait(false);
            await WriteAsync(input, directory, name, token).ConfigureAwait(false);
        }
    }

    private static async Task ExtractTarAsync(Stream stream, string directory, bool piccolo, CancellationToken token)
    {
        using var compressed = new GZipStream(stream, CompressionMode.Decompress);
        await using var reader = new TarReader(compressed);
        var links = new Dictionary<string, string>(StringComparer.Ordinal);
        var prefix = piccolo ? "" : $"llama-{RuntimeRelease.Version}/";
        while (await reader.GetNextEntryAsync(cancellationToken: token).ConfigureAwait(false) is { } entry)
        {
            if (entry.EntryType == TarEntryType.Directory && entry.Name.TrimEnd('/') + "/" == prefix)
                continue;
            if (!entry.Name.StartsWith(prefix, StringComparison.Ordinal))
                throw new InvalidDataException("Unexpected llama.cpp archive root.");
            var name = FileName(entry.Name[prefix.Length..]);
            if (!Wanted(name, piccolo))
            {
                if (piccolo)
                    throw new InvalidDataException("Unexpected file in the Piccolo runtime.");
                continue;
            }
            if (!piccolo && entry.EntryType == TarEntryType.SymbolicLink)
            {
                links.Add(name, FileName(entry.LinkName));
                continue;
            }
            if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile) || entry.DataStream is null)
                throw new InvalidDataException("Unexpected llama.cpp archive entry.");
            await WriteAsync(entry.DataStream, directory, name, token).ConfigureAwait(false);
            if (!OperatingSystem.IsWindows() && name == "llama-server")
                File.SetUnixFileMode(Path.Combine(directory, name), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        // Defer all aliases until extraction is finished. Every chain must end at one of
        // the newly created regular files and may only refer to basenames in this bundle.
        foreach (var (name, target) in links)
        {
            token.ThrowIfCancellationRequested();
            var resolved = target;
            var visited = new HashSet<string>(StringComparer.Ordinal) { name };
            while (links.TryGetValue(resolved, out var next))
            {
                if (!visited.Add(resolved))
                    throw new InvalidDataException("Cyclic runtime library alias.");
                resolved = next;
            }
            if (!File.Exists(Path.Combine(directory, resolved)))
                throw new InvalidDataException("Missing runtime library alias target.");
            File.CreateSymbolicLink(Path.Combine(directory, name), target);
        }
    }

    private static string FileName(string name)
    {
        if (name.Length is 0 or > 255 || name is "." or ".."
            || name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new InvalidDataException("Invalid filename in the llama.cpp bundle.");
        return name;
    }

    private static bool Wanted(string name, bool piccolo) =>
        name is "llama-server" or "llama-server.exe" || name.StartsWith("lib", StringComparison.Ordinal)
        || name.StartsWith("LICENSE", StringComparison.Ordinal) || name.EndsWith(".dll", StringComparison.Ordinal)
        || name.EndsWith(".metallib", StringComparison.Ordinal)
        || piccolo && name is "qwenpaw-runtime.json" or "llama-quantize" or "llama-quantize.exe"
            or "test-piccolo-layout" or "test-piccolo-layout.exe";

    private static async Task WriteAsync(Stream input, string directory, string name, CancellationToken token)
    {
        await using var output = new FileStream(Path.Combine(directory, name), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        await input.CopyToAsync(output, token).ConfigureAwait(false);
    }

    internal static async Task<bool> VerifyAsync(RuntimeRelease release, string directory, CancellationToken token)
    {
        var folder = new DirectoryInfo(directory);
        if (!folder.Exists || folder.LinkTarget != null || !File.Exists(Path.Combine(directory, release.Executable)))
            return false;
        using var payload = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var file in folder.EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (file is not FileInfo || !Wanted(file.Name, release.IsPiccolo))
                return false;
            var hash = file.LinkTarget is { } alias ? "link:" + FileName(alias)
                : await HashAsync(file.FullName, token).ConfigureAwait(false);
            payload.AppendData(Encoding.UTF8.GetBytes($"{FileName(file.Name)}\t{hash}\n"));
        }
        return Convert.ToHexStringLower(payload.GetHashAndReset()) == release.InstalledHash;
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.SequentialScan | FileOptions.Asynchronous);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
    }
}
