using System.IO.Compression;
using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Market;

public sealed partial class SkillMarket
{
    private const int MaxPackageBytes = 8 * 1024 * 1024;
    private const int MaxInstructionBytes = 256 * 1024;
    private const int MaxEntries = 256;

    public SkillPreview PreviewMarkdown(string markdown)
    {
        if (markdown.Length > MaxInstructionBytes)
            throw new InvalidDataException("SKILL.md is too large.");
        var bytes = Utf8.GetBytes(markdown);
        return Review(Text(bytes), Digest(bytes), ["SKILL.md"], [], null);
    }

    /// <summary>Pass a file explicitly selected by a local user. Never expose this path API to a model.</summary>
    public async Task<SkillPreview> PreviewArchiveAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = new FileInfo(path);
        if (!info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            info.Length is <= 0 or > MaxPackageBytes)
            throw new InvalidDataException("Select a regular ZIP file of at most 8 MiB.");
        // A file picker path may pass through a linked parent. Use the same checked
        // directory and no-follow regular-file open as other native workspace reads.
        var picker = new WorkspaceService(info.DirectoryName!);
        byte[] data = await picker.ReadBytesAsync(info.Name, cancellationToken).ConfigureAwait(false);
        return ReadArchive(data, null, cancellationToken);
    }

    public SkillPreview PreviewArchive(byte[] data)
    {
        if (data.Length > MaxPackageBytes)
            throw new InvalidDataException("ZIP files cannot exceed 8 MiB.");
        return ReadArchive(data.ToArray(), null, default);
    }

    private SkillPreview ReadArchive(byte[] data, MarketItem? item, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is 0 or > MaxPackageBytes)
            throw new InvalidDataException("Select a ZIP archive of at most 8 MiB.");
        using var buffer = new MemoryStream(data, writable: false);
        using var archive = new ZipArchive(buffer, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Utf8);
        if (archive.Entries.Count is 0 or > MaxEntries)
            throw new InvalidDataException("A package must have between 1 and 256 entries.");

        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var regular = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var members = new List<ZipArchiveEntry>();
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string path = entry.FullName;
            bool folder = path.EndsWith('/');
            string relative = folder ? path[..^1] : path;
            string[] parts = relative.Split('/');
            int type = (entry.ExternalAttributes >> 16) & 0xF000;
            if (path.Length > 512 || parts.Length > 12 || parts.Any(x => !WorkspaceService.IsSafePackageSegment(x) ||
                x != x.Trim() || x.Any(Scanner.IsHidden) || x.Normalize(NormalizationForm.FormKC) != x) ||
                path.Any(c => c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069') ||
                !seen.Add(relative.Normalize()) || entry.IsEncrypted ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0 ||
                (type != 0 && type != (folder ? 0x4000 : 0x8000)) || (folder && (entry.Length != 0 || entry.Crc32 != 0)) ||
                !folder && (entry.ExternalAttributes & (int)FileAttributes.Directory) != 0)
                throw new InvalidDataException("The ZIP contains a private, duplicated, linked, encrypted or unsafe entry.");
            for (int i = 1; i < parts.Length + (folder ? 1 : 0); i++)
            {
                string directory = string.Join('/', parts, 0, i);
                if (regular.Contains(directory) ||
                    directories.TryGetValue(directory, out var previous) && previous != directory)
                    throw new InvalidDataException("A ZIP folder has multiple spellings or aliases a file.");
                directories[directory] = directory;
            }
            if (!folder && (directories.ContainsKey(relative) || !regular.Add(relative)))
                throw new InvalidDataException("A ZIP file aliases a directory.");
            if (entry.Length < 0 || entry.Length > MaxPackageBytes - total ||
                entry.Length > 4096 && entry.Length > entry.CompressedLength * 200)
                throw new InvalidDataException("The expanded package is too large or excessively compressed.");
            total += entry.Length;
            if (!folder)
                members.Add(entry);
        }

        var descriptors = members.Where(x => x.Name.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (descriptors.Length != 1 || descriptors[0].Name != "SKILL.md" || descriptors[0].FullName.Count(c => c == '/') > 1)
            throw new InvalidDataException("Provide one SKILL.md at the root or inside a single wrapper folder.");
        var descriptor = descriptors[0];
        string prefix = descriptor.FullName[..^descriptor.Name.Length];
        if (archive.Entries.Any(x => !x.FullName.StartsWith(prefix, StringComparison.Ordinal)))
            throw new InvalidDataException("All package files must share the same root.");

        var files = new List<string> { "SKILL.md" };
        var warnings = new List<string>();
        var scanner = new Scanner(token);
        string instructions = Text(ReadEntry(descriptor));
        // A reference cannot supply missing front matter or an absent body.
        ReadVersion(instructions);
        scanner.ScanText("SKILL.md", instructions, true);
        var markdown = new StringBuilder(instructions);
        foreach (var entry in members.OrderBy(x => x.FullName, StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            if (entry == descriptor)
                continue;
            string path = entry.FullName[prefix.Length..];
            if ((path.StartsWith("references/", StringComparison.Ordinal) || path.StartsWith("docs/", StringComparison.Ordinal)) &&
                (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)))
            {
                string contents = Text(ReadEntry(entry));
                scanner.ScanText(path, contents, true);
                if (markdown.Length + contents.Length > MaxInstructionBytes)
                    throw new InvalidDataException("The combined instructions exceed 256 KiB.");
                markdown.Append("\n\n## ").Append(path).Append("\n\n").Append(contents);
                files.Add(path);
            }
            else
            {
                scanner.ScanSkipped(path, ReadEntry(entry));
                warnings.Add($"Skipped {path}. Only instructions and text references are installed.");
            }
        }
        token.ThrowIfCancellationRequested();
        return Review(markdown.ToString(), Digest(data), files, warnings, item, scanner.Report());
    }

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        byte[] data = new byte[(int)entry.Length];
        try
        {
            stream.ReadExactly(data);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("A ZIP entry exceeds its declared size.");
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("The ZIP entry is truncated.", ex);
        }
        // Check the ZIP's own CRC even for skipped files. The archive hash alone
        // cannot tell a damaged local ZIP from an intact one.
        uint crc = uint.MaxValue;
        foreach (byte value in data)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }
        if (~crc != entry.Crc32)
            throw new InvalidDataException("A ZIP entry failed its CRC check.");
        return data;
    }

    private static string Text(byte[] data)
    {
        if (data.Length > MaxInstructionBytes)
            throw new InvalidDataException("The skill text exceeds 256 KiB.");
        string value;
        try
        {
            value = Utf8.GetString(data.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? data.AsSpan(3) : data);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Skill instructions must use UTF-8.", ex);
        }
        if (value.Any(c => (char.IsControl(c) && c is not ('\t' or '\r' or '\n')) ||
            c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069'))
            throw new InvalidDataException("The skill contains binary or directional control characters.");
        return value;
    }

    private static string ReadVersion(string markdown)
    {
        using var reader = new StringReader(markdown);
        if (reader.ReadLine()?.Trim() != "---")
            throw new InvalidDataException("SKILL.md requires front matter.");
        string version = "";
        var keys = new HashSet<string>(StringComparer.Ordinal);
        while (reader.ReadLine() is { } line)
        {
            if (line.Trim() == "---")
            {
                if (string.IsNullOrWhiteSpace(reader.ReadToEnd()))
                    throw new InvalidDataException("Provide a skill body below its front matter.");
                return version;
            }
            int split = line.IndexOf(':');
            if (split <= 0)
                continue;
            string key = line[..split];
            if (key is "name" or "description" or "version" && !keys.Add(key))
                throw new InvalidDataException($"The skill repeats its {key} field.");
            if (key == "version" || key.Trim() == "builtin_skill_version" && version.Length == 0)
            {
                version = line[(split + 1)..].Trim().Trim('"', '\'');
                if (!ValidVersion(version))
                    throw new InvalidDataException("Invalid package version.");
            }
        }
        throw new InvalidDataException("Incomplete skill front matter.");
    }

    private static async Task<byte[]> ReadLimitedAsync(Stream stream, int limit, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[32 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            if (read > limit - buffer.Length)
                throw new InvalidDataException("The package or catalog response exceeds its size limit.");
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }
}
