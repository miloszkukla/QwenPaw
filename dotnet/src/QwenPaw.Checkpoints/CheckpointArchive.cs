using System.Buffers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Checkpoints;

internal sealed record Manifest(
    string Scope, string Name, DateTimeOffset CreatedUtc, bool IsPreRestore,
    Dictionary<string, FileState> Files)
{
    internal CheckpointInfo Describe(string id) => new(id, Name, CreatedUtc, Files.Count, IsPreRestore);
}

internal sealed class CheckpointArchive(string workspace, string directory, string scope)
{
    private const int MaxManifestSize = 16 * 1024 * 1024;
    private const UnixFileMode Permissions = (UnixFileMode)0x1FF;

    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static bool IsDigest(string? id) =>
        id is { Length: 64 } && id.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    internal ZipArchive Open(string id)
    {
        if (!IsDigest(id))
            throw new ArgumentException("Expected a complete checkpoint ID.", nameof(id));

        WorkspaceFiles.CheckDirectory(directory);
        var path = Path.Combine(directory, id + ".zip");
        if (!WorkspaceFiles.CheckFile(path))
            throw new FileNotFoundException("Checkpoint not found in this workspace and session.", id);
        return ZipFile.OpenRead(path);
    }

    internal async Task<Manifest> ReadAsync(ZipArchive archive, string id, CancellationToken token)
    {
        var entry = archive.GetEntry("manifest.json");
        if (entry is null || entry.Length > MaxManifestSize)
            throw new InvalidDataException("Missing or oversized checkpoint manifest.");

        var data = new byte[entry.Length];
        await using var stream = await entry.OpenAsync(token);
        await stream.ReadExactlyAsync(data, token);
        if (Convert.ToHexStringLower(SHA256.HashData(data)) != id)
            throw new InvalidDataException("Checkpoint manifest failed verification.");

        var manifest = JsonSerializer.Deserialize<Manifest>(data);
        if (manifest?.Scope != scope || manifest.Files is null)
            throw new InvalidDataException("Invalid checkpoint or scope.");
        foreach (var (relative, state) in manifest.Files)
        {
            WorkspaceFiles.Validate(relative);
            if (state is null || !IsDigest(state.Sha256) || state.Length < 0 ||
                (state.Mode is { } mode && (mode & ~Permissions) != 0) ||
                archive.GetEntry("files/" + relative)?.Length != state.Length)
                throw new InvalidDataException($"Invalid checkpoint entry '{relative}'.");
        }
        return manifest;
    }

    internal async Task<CheckpointInfo> SaveAsync(
        string name, CancellationToken token, Action<Dictionary<string, FileState>>? validateRestore = null)
    {
        var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        var output = WorkspaceFiles.CreatePrivateFile(temp);
        try
        {
            Manifest manifest;
            byte[] data;
            await using (output)
            {
                await using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var files = await ScanAsync(zip, token);
                    validateRestore?.Invoke(files);
                    manifest = new Manifest(scope, name, DateTimeOffset.UtcNow, validateRestore != null, files);
                    data = JsonSerializer.SerializeToUtf8Bytes(manifest);
                    if (data.Length > MaxManifestSize)
                        throw new InvalidDataException("Checkpoint manifest exceeds the 16 MiB limit.");
                    await using var entry = await zip.CreateEntry("manifest.json").OpenAsync(token);
                    await entry.WriteAsync(data, token);
                }
                output.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            var id = Convert.ToHexStringLower(SHA256.HashData(data));
            WorkspaceFiles.CheckDirectory(directory);
            File.Move(temp, Path.Combine(directory, id + ".zip"));
            return manifest.Describe(id);
        }
        catch
        {
            WorkspaceFiles.CheckDirectory(directory);
            File.Delete(temp);
            throw;
        }
    }

    internal async Task<Dictionary<string, FileState>> ScanAsync(ZipArchive? archive, CancellationToken token)
    {
        var files = new Dictionary<string, FileState>(StringComparer.Ordinal);
        foreach (var (relative, path) in WorkspaceFiles.Enumerate(workspace, token))
        {
            await using var output = archive is null ? null :
                await archive.CreateEntry("files/" + relative, CompressionLevel.Fastest).OpenAsync(token);
            files.Add(relative, await InspectAsync(path, output, token));
        }
        return files;
    }

    internal static async Task<FileState> InspectAsync(string path, Stream? output, CancellationToken token)
    {
        if (!WorkspaceFiles.CheckFile(path))
            throw new FileNotFoundException("Workspace file disappeared.", path);

        await using var input = WorkspaceFiles.OpenRead(path);
        UnixFileMode? mode = OperatingSystem.IsWindows() ? null : File.GetUnixFileMode(input.SafeFileHandle) & Permissions;
        var length = input.Length;
        var hash = await CopyAsync(input, output, length, token);
        return new FileState(hash, length, mode);
    }

    internal static async Task<string> CopyAsync(Stream source, Stream? output, long length, CancellationToken token)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int read;
            while ((read = await source.ReadAsync(buffer, token)) != 0)
            {
                length -= read;
                if (length < 0)
                    throw new InvalidDataException("File exceeds its expected length.");
                hash.AppendData(buffer, 0, read);
                if (output != null)
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (length != 0)
                throw new InvalidDataException("Truncated file.");
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
