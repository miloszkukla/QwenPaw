using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Local;

/// <summary>Atomic, owner-local reference metadata. Reading or forgetting an entry never opens its source.</summary>
internal sealed class ModelRegistry(string root)
{
    internal const int Maximum = 128;
    private const int ByteLimit = 4 * 1024 * 1024;
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;
    private static readonly JsonSerializerOptions Json = new()
    {
        MaxDepth = 4,
        AllowDuplicateProperties = false,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    private sealed record Manifest(int Version, LocalModelEntry[] Entries);
    private readonly string _path = Path.Combine(root, "gguf-library.json");
    private readonly string _lockPath = Path.Combine(root, ".gguf-library.lock");

    internal static void RequireAlias(string alias)
    {
        if (string.IsNullOrEmpty(alias) || alias.Length > 48 || alias is "qwenpaw-local" or "flash" or "piccolo" ||
            alias[0] == '-' || alias[^1] == '-' || alias.Contains("--", StringComparison.Ordinal) ||
            alias.Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))
            throw new ArgumentException("Choose an unreserved alias with up to 48 lowercase letters, digits and separating hyphens.");
    }

    internal static void RequireDigest(string sha256)
    {
        if (sha256 is not { Length: 64 } || !sha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Provide a full 64-digit hexadecimal SHA-256 or omit it.");
    }

    internal LocalModelEntry[] Read()
    {
        var file = ModelPaths.RegularFile(_path);
        if (!file.Exists) return [];
        if (file.Length is < 1 or > ByteLimit) throw Invalid();
        using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        CheckPrivate(stream);
        long length = stream.Length;
        if (length is < 1 or > ByteLimit) throw Invalid();
        byte[] bytes = new byte[length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw Invalid();
        try
        {
            var document = JsonSerializer.Deserialize<Manifest>(bytes, Json);
            if (document is not { Version: 1, Entries.Length: <= Maximum })
                throw Invalid();
            var aliases = new HashSet<string>(StringComparer.Ordinal);
            var revisions = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in document.Entries)
            {
                if (entry == null || entry.Size < 24 || entry.GgufVersion is not (2 or 3) ||
                    entry.RegisteredAt == default || !aliases.Add(entry.Alias) ||
                    !Guid.TryParseExact(entry.Revision, "N", out var revision) || revision == Guid.Empty ||
                    entry.Revision != revision.ToString("N") || !revisions.Add(entry.Revision))
                    throw Invalid();
                RequireAlias(entry.Alias);
                RequireDigest(entry.Sha256);
                ModelPaths.RequireModelPath(entry.ModelPath);
            }
            return document.Entries;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException)
        {
            throw Invalid();
        }
    }

    internal void Add(LocalModelEntry entry, VerifiedGguf verified, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = Lock();
        var current = Read();
        if (current.Any(existing => existing.Alias == entry.Alias))
            throw new InvalidOperationException("This model alias is already registered. Forget the old reference first.");
        if (current.Length >= Maximum) throw new InvalidOperationException("The local model library is full.");
        verified.CheckCurrent();
        token.ThrowIfCancellationRequested();
        Write([.. current, entry]);
    }

    internal bool Forget(string alias, string? expectedRevision)
    {
        RequireAlias(alias);
        if (!Read().Any(entry => entry.Alias == alias)) return false;
        using var lease = Lock();
        var current = Read();
        var entry = current.SingleOrDefault(item => item.Alias == alias);
        if (entry == null) return false;
        RequireRevision(entry, expectedRevision);
        Write(current.Where(item => item.Alias != alias).ToArray());
        return true;
    }

    internal static void RequireRevision(LocalModelEntry entry, string? expectedRevision)
    {
        if (expectedRevision != null && entry.Revision != expectedRevision)
            throw new InvalidOperationException("The local model registration changed. Select it again.");
    }

    private FileStream Lock()
    {
        ModelPaths.CheckDirectory(root);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, Private | UnixFileMode.UserExecute);
        var file = ModelPaths.RegularFile(_lockPath);
        if (file.Exists && file.Length != 0) throw Invalid();
        var stream = new FileStream(_lockPath, Options(FileMode.OpenOrCreate));
        try
        {
            CheckPrivate(stream);
            if (stream.Length != 0) throw Invalid();
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private void Write(LocalModelEntry[] entries)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(new Manifest(1, entries), Json);
        if (data.Length > ByteLimit) throw Invalid();
        string temporary = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        var stream = new FileStream(temporary, Options(FileMode.CreateNew));
        try
        {
            using (stream)
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            ModelPaths.RegularFile(_path);
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static FileStreamOptions Options(FileMode mode)
    {
        var options = new FileStreamOptions { Mode = mode, Access = FileAccess.ReadWrite, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = Private;
        return options;
    }

    private static void CheckPrivate(FileStream file)
    {
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(file.SafeFileHandle) & ~Private) != 0)
            throw new IOException("Keep local model registration files private to the owner.");
    }

    private static InvalidDataException Invalid() =>
        new("The local model library is damaged or has an unsupported format.");
}