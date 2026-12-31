using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QwenPaw.Memory;

/// <summary>Parses the front matter and links relevant to QwenPaw without evaluating YAML directives.</summary>
internal static class MemoryMarkdown
{
    private static readonly Regex Wiki = new(@"\[\[([^\]\r\n|#]+)(?:[#|][^\]\r\n]*)?\]\]", RegexOptions.NonBacktracking);
    private static readonly Regex Chat = new(@"qwenpaw://chat/[A-Za-z0-9._%~-]+(?:/message/[A-Za-z0-9._%~-]+)?",
        RegexOptions.NonBacktracking);
    private static readonly Regex Hashtag = new(@"(?:^|\s)#([\p{L}\p{N}_-]+)", RegexOptions.NonBacktracking);

    public static string Revision(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public static string Clip(string value, int limit)
    {
        if (value.Length <= limit)
            return value;
        int length = limit - 1;
        if (char.IsHighSurrogate(value[length - 1]))
            length--;
        return value[..length] + "…";
    }

    public static string ValidatePath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        string normalized = path.Replace('\\', '/');
        if (normalized == "MEMORY.md")
            return normalized;
        if ((!normalized.StartsWith("memory/", StringComparison.Ordinal) &&
             !normalized.StartsWith("digest/", StringComparison.Ordinal)) ||
            !normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
            normalized.Split('/').Any(s => s is "" or "." or ".." || s.StartsWith('.')))
            throw new ArgumentException("Choose MEMORY.md or a Markdown note under memory/ or digest/.");
        return normalized;
    }

    public static string Scalar(string text)
    {
        text = text.Trim();
        if (text.Length > 1 && text[0] == '"' && text[^1] == '"')
        {
            try
            {
                return JsonSerializer.Deserialize<string>(text) ?? "";
            }
            catch (JsonException) { }
        }
        return text.Trim('"', '\'');
    }

    public static string[] Lines(string content) => content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');

    public static int BodyStart(string[] lines)
    {
        if (lines[0].Trim() != "---")
            return 0;
        int end = Array.FindIndex(lines, 1, line => line.Trim() == "---");
        return end < 0 ? 0 : end + 1;
    }

    public static MemoryDocument Parse(string path, string content, string? revision = null)
    {
        var lines = Lines(content);
        int start = BodyStart(lines);
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var links = new HashSet<string>(StringComparer.Ordinal);
        var sources = new HashSet<string>(StringComparer.Ordinal);
        string? title = null;
        string? description = null;
        bool inTags = false;
        for (int i = 1; i < start - 1; i++)
        {
            string line = lines[i];
            if (inTags && line.TrimStart().StartsWith("- ", StringComparison.Ordinal))
            {
                tags.Add(Scalar(line.TrimStart()[2..]));
                continue;
            }

            inTags = false;
            int separator = line.IndexOf(':');
            if (separator <= 0)
                continue;
            string key = line[..separator].Trim();
            string value = line[(separator + 1)..].Trim();
            switch (key)
            {
                case "name":
                case "title":
                    title = Scalar(value);
                    break;
                case "description":
                    description = Scalar(value);
                    break;
                case "source_conversation":
                    sources.Add(Scalar(value));
                    break;
                case "tags":
                case "memory_tags":
                    inTags = true;
                    foreach (var tag in value.Trim('[', ']').Split(',', StringSplitOptions.RemoveEmptyEntries))
                        tags.Add(Scalar(tag));
                    break;
            }
        }

        bool code = false;
        foreach (var line in lines.Skip(start))
        {
            string trimmed = line.Trim();
            if (IsFence(trimmed))
                code = !code;
            if (code || trimmed.StartsWith("<!--", StringComparison.Ordinal))
                continue;
            if (trimmed.StartsWith("# ", StringComparison.Ordinal))
                title ??= trimmed[2..].Trim();
            else if (!string.IsNullOrEmpty(trimmed) && !trimmed.StartsWith('#'))
                description ??= Clip(trimmed, 220);

            foreach (Match tag in Hashtag.Matches(line))
                tags.Add(tag.Groups[1].Value);
            foreach (Match link in Wiki.Matches(line))
            {
                string target = link.Groups[1].Value.Trim().Replace('\\', '/');
                if (!target.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    target += ".md";
                try
                {
                    if (target != path)
                        links.Add(ValidatePath(target));
                }
                catch (ArgumentException) { }
            }
            if (ResourceText.Citation(trimmed) is string source)
                sources.Add(source);
            foreach (Match link in Chat.Matches(line))
                sources.Add(link.Value);
        }

        tags.RemoveWhere(t => string.IsNullOrWhiteSpace(t) || t.Length > 96 || t.Any(char.IsControl));
        sources.RemoveWhere(string.IsNullOrWhiteSpace);
        return new(path, Clip(title ?? Path.GetFileNameWithoutExtension(path), 200),
            Clip(description ?? "", 400), content, revision ?? Revision(content),
            tags.Order(StringComparer.OrdinalIgnoreCase).ToArray(), links.Order(StringComparer.Ordinal).ToArray(),
            sources.Order(StringComparer.Ordinal).ToArray());
    }

    // Keep source line numbers stable while hiding references beyond a retrieval scope.
    internal static string ScopedContent(string content, Func<string, bool> include)
    {
        var lines = Lines(content);
        for (int i = 0; i < lines.Length; i++)
        {
            foreach (Match link in Wiki.Matches(lines[i]))
            {
                string target = link.Groups[1].Value.Trim().Replace('\\', '/');
                if (!target.EndsWith(".md", StringComparison.OrdinalIgnoreCase)) target += ".md";
                if (!include(target))
                {
                    lines[i] = "";
                    break;
                }
            }
        }
        return string.Join('\n', lines);
    }

    public static bool IsFence(string line) => line.StartsWith("```", StringComparison.Ordinal) ||
        line.StartsWith("~~~", StringComparison.Ordinal);

    public static string ManagedBlock(string existing, string label, string body)
    {
        string start = $"<!-- {label}:auto -->";
        string end = $"<!-- /{label}:auto -->";
        string newline = existing.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        string block = start + newline + body.ReplaceLineEndings(newline).TrimEnd() + newline + end;
        int opening = existing.IndexOf(start, StringComparison.Ordinal);
        int closing = existing.IndexOf(end, StringComparison.Ordinal);
        if (opening == -1 && closing == -1)
            return existing + (existing.EndsWith('\n') ? "" : newline) + newline + block + newline;
        if (opening == -1 || closing <= opening ||
            existing.LastIndexOf(start, StringComparison.Ordinal) != opening ||
            existing.LastIndexOf(end, StringComparison.Ordinal) != closing)
            throw new InvalidDataException("A generated memory block has incomplete or duplicate markers.");
        return existing[..opening] + block + existing[(closing + end.Length)..];
    }

    public static string SafeLine(string value) =>
        Clip(value.ReplaceLineEndings(" ").Replace("<!--", "&lt;!--").Replace("[[", "［［").Trim(), 220);
}
