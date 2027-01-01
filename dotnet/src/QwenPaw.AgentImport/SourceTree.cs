using System.Text;
using System.Text.Json;

namespace QwenPaw.AgentImport;

/// <summary>Provider readers only see root-relative names and bounded, fingerprinted snapshots.</summary>
internal sealed partial class SourceTree
{
    private static readonly UTF8Encoding Strict = new(false, true);
    private readonly ImportScan _scan;
    private readonly string _scope;
    internal string Root { get; }

    internal SourceTree(ImportScan scan, string root, string scope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        if (!Path.IsPathFullyQualified(root) || root.StartsWith(@"\\", StringComparison.Ordinal) ||
            root.StartsWith("//", StringComparison.Ordinal) || root.StartsWith("/proc/", StringComparison.Ordinal) ||
            root.StartsWith("/dev/", StringComparison.Ordinal))
            throw new ArgumentException("Supply an absolute local source directory.", nameof(root));
        _scan = scan;
        _scope = scope;
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (Root == Path.GetPathRoot(Root) || !Directory.Exists(Root))
            throw new DirectoryNotFoundException("Choose an existing provider directory.");
        for (var dir = new DirectoryInfo(Root); dir != null; dir = dir.Parent)
            if (Linked(dir)) throw new InvalidDataException("A source directory is linked.");
        if (OperatingSystem.IsWindows() && new DriveInfo(Path.GetPathRoot(Root)!).DriveType == DriveType.Network)
            throw new ArgumentException("Use a local source drive.", nameof(root));
    }

    private static bool Linked(FileSystemInfo item) =>
        item.LinkTarget != null || (item.Attributes & FileAttributes.ReparsePoint) != 0;

    private static bool Safe(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.Length > 255 ||
            name.Any(char.IsControl) || name.IndexOfAny(['\\', '/', ':']) >= 0) return false;
        if (!OperatingSystem.IsWindows()) return true;
        string stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return name[^1] is not (' ' or '.') && stem is not ("CON" or "NUL" or "AUX" or "PRN") &&
            !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) ||
                stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]));
    }

    private string? Resolve(string relative, bool folder)
    {
        _scan.Token.ThrowIfCancellationRequested();
        string result = Root;
        var root = new DirectoryInfo(result);
        if (!root.Exists || Linked(root)) throw new InvalidDataException("The selected source changed.");
        if (relative == "" && folder) return result;
        var parts = relative.Split('/');
        if (parts.Length > 32 || !parts.All(Safe)) return null;
        for (int i = 0; i < parts.Length; i++)
        {
            result = Path.Combine(result, parts[i]);
            FileSystemInfo item = folder || i != parts.Length - 1 ? new DirectoryInfo(result) : new FileInfo(result);
            if (item.LinkTarget != null || item.Exists && Linked(item))
            {
                _scan.Warn("Skipped a linked source entry.");
                return null;
            }
            if (!item.Exists) return null;
        }
        return result;
    }

    // The presence of a damaged newer store must still suppress fallback to an older version.
    internal bool Exists(string path)
    {
        int slash = path.LastIndexOf('/');
        try
        {
            string? parent = Resolve(slash < 0 ? "" : path[..slash], true);
            string name = path[(slash + 1)..];
            if (parent == null || !Safe(name)) return false;
            var file = new FileInfo(Path.Combine(parent, name));
            return file.LinkTarget != null || file.Exists || Directory.Exists(file.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    private IEnumerable<SourceFile> List(string directory, string? suffix, int depth)
    {
        var items = new List<SourceFile>();
        try
        {
            string? path = Resolve(directory, true);
            if (path == null) return items;
            foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                if (!_scan.Admit(entries: 1)) break;
                if (!Safe(item.Name)) continue;
                if (Linked(item)) { _scan.Warn("Skipped a linked source entry."); continue; }
                string relative = directory.Length == 0 ? item.Name : directory + "/" + item.Name;
                if (item is DirectoryInfo && suffix != null && depth > 0)
                    items.AddRange(List(relative, suffix, depth - 1));
                else if (item is DirectoryInfo ? suffix == null :
                    suffix != null && item.Name.EndsWith(suffix, StringComparison.Ordinal))
                    items.Add(new(relative, item.LastWriteTimeUtc));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _scan.Warn("Some source entries could not be enumerated.");
        }
        return items;
    }

    internal SourceFile[] Files(string directory, string suffix, int maxDepth = 0) =>
        List(directory, suffix, Math.Clamp(maxDepth, 0, 16)).OrderBy(x => x.Path, StringComparer.Ordinal).ToArray();

    internal string[] Directories(string directory) =>
        List(directory, null, 0).Select(x => x.Path).Order(StringComparer.Ordinal).ToArray();

    private byte[]? Read(string path, int maxBytes)
    {
        try
        {
            string? full = Resolve(path, false);
            if (full == null) return null;
            using var file = OpenRegular(full);
            long length = file.Length;
            if (length > Math.Min(maxBytes, 64 << 20))
            {
                _scan.Warn("Skipped an oversized source file.");
                return null;
            }
            if (!_scan.Admit(bytes: (int)length)) return null;
            var bytes = new byte[(int)length];
            for (int i = 0; i < length; i += 65536)
            {
                _scan.Token.ThrowIfCancellationRequested();
                file.ReadExactly(bytes.AsSpan(i, Math.Min(65536, bytes.Length - i)));
            }
            if (file.ReadByte() != -1 || Resolve(path, false) != full)
                throw new InvalidDataException("The source changed while reading.");
            _scan.Record(_scope + "/" + path, bytes);
            return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _scan.Warn("Skipped an unreadable or unsafe source file.");
            return null;
        }
    }

    internal string? Text(string path, int maxBytes = 2097152)
    {
        var bytes = Read(path, maxBytes);
        if (bytes == null) return null;
        try { return Strict.GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { _scan.Warn("Skipped malformed UTF-8."); return null; }
    }

    internal IEnumerable<JsonElement> JsonLines(string path)
    {
        byte[]? bytes = Read(path, 64 << 20);
        if (bytes == null) yield break;
        // Reject an over-limit file as a unit, before admitting even the first line.
        int lines = 0;
        for (int i = 0; i < bytes.Length;)
        {
            int end = Array.IndexOf(bytes, (byte)'\n', i);
            if (end < 0) end = bytes.Length;
            if (end - i > 4 << 20 || ++lines > 100_000)
            {
                _scan.Warn("Skipped a transcript over the line limit.");
                yield break;
            }
            i = end + 1;
        }
        if (!_scan.Admit(lines: lines)) yield break;
        var options = new JsonDocumentOptions { MaxDepth = 48, AllowDuplicateProperties = false };
        for (int i = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? 3 : 0; i < bytes.Length;)
        {
            _scan.Token.ThrowIfCancellationRequested();
            int end = Array.IndexOf(bytes, (byte)'\n', i);
            if (end < 0) end = bytes.Length;
            int start = i;
            i = end + 1;
            if (end == start) continue;
            JsonElement value;
            try
            {
                Strict.GetCharCount(bytes, start, end - start);
                var reader = new Utf8JsonReader(bytes.AsSpan(start, end - start), new JsonReaderOptions { MaxDepth = 48 });
                while (reader.Read())
                    if (reader.ValueIsEscaped && reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                        _ = reader.GetString();
                value = JsonElement.Parse(bytes.AsSpan(start, end - start), options);
            }
            catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
            {
                _scan.Warn("Ignored a malformed JSONL record.");
                continue;
            }
            if (value.ValueKind == JsonValueKind.Object) yield return value;
        }
    }
}
