using System.Text;
using System.Text.RegularExpressions;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    private const int MaxToolChars = 50_000;
    private const int MaxHits = 200;
    private static readonly HashSet<string> SkipSearchDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "__pycache__", "venv", "bin", "obj", "dist", "build"
    };

    private static readonly HashSet<string> BinaryExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".ico", ".webp", ".svg", ".mp3", ".mp4", ".avi",
        ".mov", ".wav", ".zip", ".tar", ".gz", ".7z", ".rar", ".pdf", ".doc", ".docx", ".xls",
        ".xlsx", ".ppt", ".pptx", ".exe", ".dll", ".so", ".dylib", ".bin", ".dat", ".woff", ".woff2",
        ".ttf", ".otf", ".pyc", ".class", ".o", ".a"
    };

    public IReadOnlyList<string> Glob(string pattern, string path = ".", CancellationToken cancellationToken = default)
    {
        var matcher = GlobPattern(pattern);
        using var root = new WorkspacePath(this, path);
        bool recursive = pattern.Contains('/') || pattern.Contains('\\') || pattern.Contains("**", StringComparison.Ordinal);
        return Walk(path, recursive, search: true, cancellationToken)
            .Where(item => !item.IsDirectory && matcher.IsMatch(Below(root.Relative, item.Path)))
            .Select(item => item.Path).Take(MaxHits).Order(StringComparer.Ordinal).ToList();
    }

    private static string Below(string root, string path) => root == "." ? path : path[(root.Length + 1)..];

    private static Regex GlobPattern(string pattern, bool matchName = false, bool ignoreCase = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (pattern.Length > 512)
            throw new ArgumentException("Glob patterns cannot exceed 512 characters.");

        string normalized = pattern.Replace('\\', '/');
        if (normalized.StartsWith("./", StringComparison.Ordinal))
            normalized = normalized[2..];
        var expression = new StringBuilder(matchName && !normalized.Contains('/') ? "^(?:.*/)?" : "^");
        for (int i = 0; i < normalized.Length; i++)
        {
            if (normalized.AsSpan(i).StartsWith("**/"))
            {
                expression.Append("(?:.*/)?");
                i += 2;
            }
            else if (normalized.AsSpan(i).StartsWith("**"))
            {
                expression.Append(".*");
                i++;
            }
            else
                expression.Append(normalized[i] switch
                {
                    '*' => "[^/]*",
                    '?' => "[^/]",
                    _ => Regex.Escape(normalized[i].ToString())
                });
        }

        return new Regex(expression.Append('$').ToString(),
            RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
            (ignoreCase || OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None));
    }

    public Task<string> SearchAsync(string pattern, string path = ".", bool isRegex = false, bool caseSensitive = true,
        int contextLines = 0, string? includePattern = null, bool showFile = true,
        CancellationToken cancellationToken = default) =>
        Task.Run(() => Search(pattern, path, isRegex, caseSensitive, contextLines, includePattern, showFile,
            cancellationToken), cancellationToken);

    private string Search(string pattern, string path, bool isRegex, bool caseSensitive, int contextLines,
        string? includePattern, bool showFile, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        if (pattern.Length > 1024)
            throw new ArgumentException("Search patterns cannot exceed 1,024 characters.");
        var alternatives = pattern.Split('|', StringSplitOptions.RemoveEmptyEntries);
        string expression = isRegex ? pattern : alternatives.Length == 0 ? Regex.Escape(pattern)
            : string.Join('|', alternatives.Select(Regex.Escape));
        var matcher = new Regex(expression, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant |
            (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase), TimeSpan.FromSeconds(1));
        var filter = string.IsNullOrEmpty(includePattern) ? null : GlobPattern(includePattern, matchName: true);
        contextLines = Math.Clamp(contextLines, 0, 5);

        using var root = new WorkspacePath(this, path);
        bool singleFile = File.Exists(root.FullName);
        var files = singleFile
            ? [new WorkspaceEntry(root.Relative, Path.GetFileName(root.Relative), false, 0, default)]
            : Walk(path, recursive: true, search: true, token);

        int hits = 0;
        var output = new StringBuilder();
        long remaining = 128L * 1024 * 1024;
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            if (file.IsDirectory || file.Size > 2 * 1024 * 1024 || BinaryExtensions.Contains(Path.GetExtension(file.Name)))
                continue;
            if (filter != null && !filter.IsMatch(singleFile ? file.Name : Below(root.Relative, file.Path)))
                continue;
            if ((remaining -= file.Size) < 0)
                return output.AppendLine("[Scan limit reached. Select a smaller folder.]").ToString();

            string content;
            try
            {
                content = WorkspaceText.Lines(ReadText(file.Path, token, singleFile ? MaxTextBytes : 2 * 1024 * 1024));
            }
            catch (Exception ex) when (!singleFile && ex is IOException or InvalidDataException
                                          or UnauthorizedAccessException or DecoderFallbackException)
            {
                continue;
            }

            var lines = content.Split('\n');
            int lastPrinted = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                if (!matcher.IsMatch(lines[i]))
                    continue;
                if (!showFile && !singleFile && lastPrinted == -1)
                    output.AppendLine(file.Path);
                int start = Math.Max(0, i - contextLines);
                if (contextLines != 0 && lastPrinted >= 0 && start > lastPrinted + 1)
                    output.AppendLine("---");
                for (int j = Math.Max(start, lastPrinted + 1); j <= Math.Min(i + contextLines, lines.Length - 1); j++)
                {
                    if (showFile)
                        output.Append(file.Path).Append(':');
                    output.Append(j + 1).Append(": ").AppendLine(Clip(lines[j], MaxToolChars));
                    lastPrinted = j;
                    if (output.Length >= MaxToolChars)
                        return Clip(output.ToString(), MaxToolChars);
                }
                if (++hits >= MaxHits)
                    return output.AppendLine("[Match limit reached. Narrow the search.]").ToString();
            }
        }
        return hits == 0 ? "No matches found." : output.ToString().TrimEnd();
    }

    private string ReadLines(string path, int start, int? end, CancellationToken token, bool forScroll)
    {
        if (forScroll) return ReadScrollLines(path, start, end, token);
        var lines = WorkspaceText.Lines(ReadText(path, token)).Split('\n');
        start = Math.Max(1, start);
        int last = Math.Min(end ?? lines.Length, lines.Length);
        if (start > last)
            throw new ArgumentException($"Requested range is outside this file's {lines.Length} lines.");

        var output = new StringBuilder();
        for (int number = start; number <= last; number++)
        {
            string line = lines[number - 1];
            if (number > start && output.Length + (long)line.Length + 1 > MaxToolChars - 100)
                return output.Append($"\n[Continue with start_line={number}.]").ToString();
            if (number > start)
                output.Append('\n');
            output.Append(Clip(line, MaxToolChars - 100));
        }
        if (last < lines.Length)
            output.Append($"\n[Continue with start_line={last + 1}.]");
        return output.ToString();
    }

    private static string Clip(string value, int limit)
    {
        const string suffix = "… [truncated]";
        if (value.Length <= limit)
            return value;
        int length = limit - suffix.Length;
        if (char.IsHighSurrogate(value[length - 1]))
            length--;
        return value[..length] + suffix;
    }
}
