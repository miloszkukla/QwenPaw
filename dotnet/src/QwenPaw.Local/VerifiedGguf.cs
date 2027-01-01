using System.Security.Cryptography;

namespace QwenPaw.Local;

internal static class ModelPaths
{
    internal static void RequirePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Length > 4096 || !Path.IsPathFullyQualified(path)
            || path.StartsWith("//", StringComparison.Ordinal) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.Any(c => char.IsControl(c) || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069')
            || OperatingSystem.IsWindows() && (path.AsSpan(2).Contains(':') ||
                path.Split('\\', '/').Any(WindowsDeviceOrAlias))
            || Path.GetFullPath(path) != path)
            throw new ArgumentException("Choose a fully qualified local file path without traversal or device names.");
    }

    internal static bool WindowsDeviceOrAlias(string part)
    {
        if (part.EndsWith('.') || part.EndsWith(' ')) return true;
        string stem = part.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(stem[3]);
    }

    internal static void RequireModelPath(string path)
    {
        RequirePath(path);
        string name = Path.GetFileNameWithoutExtension(path);
        if (!Path.GetExtension(path).Equals(".gguf", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Choose a local .gguf file.");
        // llama.cpp can infer sibling shard names from this suffix.
        if (name.Length >= 14 && name.AsSpan(^9..^5).Equals("-of-", StringComparison.OrdinalIgnoreCase)
            && name[^14..^9].All(char.IsAsciiDigit) && name[^5..].All(char.IsAsciiDigit))
            throw new InvalidDataException("Choose a single-file GGUF instead of a named shard.");
    }

    internal static void CheckDirectory(string path)
    {
        RequirePath(path);
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(path)!).DriveType == DriveType.Network)
            throw new IOException("Choose a model directory on a local drive.");
        var chain = new Stack<DirectoryInfo>();
        for (var item = new DirectoryInfo(path); item != null; item = item.Parent)
            chain.Push(item);
        while (chain.TryPop(out var folder))
        {
            if (folder.LinkTarget != null || folder.Exists && (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A model path cannot pass through a linked directory.");
        }
    }

    internal static FileInfo RegularFile(string path)
    {
        CheckDirectory(Path.GetDirectoryName(path)!);
        var file = new FileInfo(path);
        if (file.LinkTarget != null || file.Exists &&
            (file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Device | FileAttributes.Offline)) != 0)
            throw new IOException("Choose a regular local file without symbolic links or reparse points.");
        if (Directory.Exists(path))
            throw new IOException("A file path cannot refer to a directory.");
        return file;
    }
}

/// <summary>Keep a read handle through verification and server startup. No weight file is copied or opened for writing.</summary>
internal sealed class VerifiedGguf : IDisposable
{
    private readonly FileStream _stream;
    private readonly DateTime _modified;
    private readonly DateTime _created;
    internal long Size { get; }
    internal int Version { get; private set; }
    internal string Sha256 { get; private set; } = "";

    private VerifiedGguf(FileStream stream, FileInfo file)
    {
        _stream = stream;
        Size = file.Length;
        _created = file.CreationTimeUtc;
        _modified = file.LastWriteTimeUtc;
        CheckCurrent();
    }

    internal static async Task<VerifiedGguf> OpenAsync(string path, string? expectedSha256, long? expectedSize,
        IProgress<LocalProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ModelPaths.RequireModelPath(path);
        var file = ModelPaths.RegularFile(path);
        if (!file.Exists)
            throw new FileNotFoundException("The selected GGUF file is missing.", path);
        if (file.Length < 24 || expectedSize != null && file.Length != expectedSize)
            throw new InvalidDataException("The GGUF is incomplete or its file size changed.");
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024,
            FileOptions.SequentialScan | FileOptions.Asynchronous);
        try
        {
            var verified = new VerifiedGguf(stream, file);
            progress?.Report(new("Checking GGUF", 0, file.Length));
            verified.Version = await Task.Run(() => GgufHeader.Read(stream, token), token).ConfigureAwait(false);
            stream.Position = 0;
            verified.Sha256 = await verified.HashAsync(progress, token).ConfigureAwait(false);
            if (expectedSha256 != null && !verified.Sha256.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The GGUF SHA-256 does not match the approved file.");
            token.ThrowIfCancellationRequested();
            verified.CheckCurrent();
            return verified;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<string> HashAsync(IProgress<LocalProgress>? progress, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[256 * 1024];
        long read = 0;
        long last = 0;
        while (read < Size)
        {
            int length = (int)Math.Min(Size - read, buffer.Length);
            await _stream.ReadExactlyAsync(buffer.AsMemory(0, length), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, length);
            read += length;
            if (read == Size || read - last >= 4 * 1024 * 1024)
            {
                progress?.Report(new("Verifying GGUF", read, Size));
                last = read;
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal void CheckCurrent()
    {
        var file = ModelPaths.RegularFile(_stream.Name);
        var handle = _stream.SafeFileHandle;
        if (!file.Exists || file.Length != Size || _stream.Length != Size ||
            file.LastWriteTimeUtc != _modified || File.GetLastWriteTimeUtc(handle) != _modified ||
            file.CreationTimeUtc != _created || File.GetCreationTimeUtc(handle) != _created)
            throw new InvalidDataException("The GGUF changed while it was being verified or loaded.");
    }

    public void Dispose() => _stream.Dispose();
}