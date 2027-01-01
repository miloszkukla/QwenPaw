using System.Text;
using System.Text.RegularExpressions;

namespace QwenPaw.Workspace;

internal sealed record WorkspaceText(string Content, Encoding Encoding)
{
    private static readonly UTF8Encoding PlainUtf8 = new(false, true);
    private static readonly UTF8Encoding BomUtf8 = new(true, true);
    private static readonly Encoding[] WithPreamble =
    [
        BomUtf8, new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
        new UnicodeEncoding(false, true, true), new UnicodeEncoding(true, true, true)
    ];

    private static readonly Regex Credentials = new(
        """-----BEGIN [A-Z ]*PRIVATE KEY-----|(?:\b|_)(?:api[_-]?key|client[_-]?secret|secret[_-]?access[_-]?key|password|token|secret)["']?\s*[:=]\s*["']?[^\s"']{6,}|""" +
        """\bBearer\s+[A-Za-z0-9._-]{12,}|\b(?:sk-|gh[psuor]_|github_pat_|xox[baprs]-)[A-Za-z0-9_-]{20,}""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static bool ContainsCredentials(string value) => Credentials.IsMatch(value);
    internal static bool ContainsCredentials(ReadOnlySpan<char> value) => Credentials.IsMatch(value);

    public static void CheckDownload(byte[] data)
    {
        // Inspect text-like bytes before returning an attachment. Use overlapping
        // windows so that a typical credential straddling a chunk is still seen.
        Encoding encoding = Encoding.UTF8;
        foreach (var candidate in WithPreamble)
        {
            if (data.AsSpan().StartsWith(candidate.Preamble))
            {
                encoding = Encoding.GetEncoding(candidate.CodePage);
                break;
            }
        }
        const int stride = 64 * 1024;
        for (int i = 0; i < data.Length; i += stride)
        {
            string part = encoding.GetString(data, i, Math.Min(data.Length - i, stride + 1024));
            if (ContainsCredentials(part))
                throw new UnauthorizedAccessException("This attachment appears to contain credentials.");
        }
    }

    public static WorkspaceText New(string path) =>
        new("", Path.GetExtension(path).ToLowerInvariant() is ".csv" or ".tsv" or ".tab" ? BomUtf8 : PlainUtf8);

    public static WorkspaceText Decode(byte[] data)
    {
        foreach (var encoding in WithPreamble)
        {
            if (data.AsSpan().StartsWith(encoding.Preamble))
                return Check(encoding.GetString(data.AsSpan(encoding.Preamble.Length)), encoding);
        }

        if (data.Contains((byte)0))
            throw new InvalidDataException("A binary file cannot be opened as text.");

        try
        {
            return Check(PlainUtf8.GetString(data), PlainUtf8);
        }
        catch (DecoderFallbackException)
        {
            // Upstream also supports legacy Chinese and Western text. Decode
            // strictly and refuse to introduce lossy substitutions on save.
            foreach (int codePage in new[] { 936, 1252 })
            {
                var encoding = CodePagesEncodingProvider.Instance.GetEncoding(codePage,
                    EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                if (encoding == null)
                    continue;
                try
                {
                    string value = encoding.GetString(data);
                    if (encoding.GetBytes(value).AsSpan().SequenceEqual(data))
                        return Check(value, encoding);
                }
                catch (DecoderFallbackException) { }
            }
            throw new InvalidDataException("Unsupported text encoding.");
        }
    }

    private static WorkspaceText Check(string text, Encoding encoding)
    {
        if (text.Any(c => c == '\0' || (char.IsControl(c) && !char.IsWhiteSpace(c))))
            throw new InvalidDataException("A binary file cannot be opened as text.");
        if (ContainsCredentials(text))
            throw new UnauthorizedAccessException("This file appears to contain credentials.");
        return new(text, encoding);
    }

    public byte[] Encode(string value)
    {
        Check(value, Encoding);
        return [.. Encoding.Preamble, .. Encoding.GetBytes(value)];
    }

    public static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    /// <summary>Match in an LF view and copy the original spans between matches.
    /// Reuse each original line break when the replacement has the same number.</summary>
    public static string Replace(string original, string oldText, string newText, int limit)
    {
        ArgumentException.ThrowIfNullOrEmpty(oldText);
        var normalized = Lines(original);
        var needle = Lines(oldText);
        var replacement = Lines(newText);
        int hit = normalized.IndexOf(needle, StringComparison.Ordinal);
        if (hit < 0)
            throw new InvalidOperationException("The old text was not found. Read the file before editing it.");

        var result = new StringBuilder();
        bool positional = needle.Count(c => c == '\n') == replacement.Count(c => c == '\n');
        int sourceIndex = 0, normalizedIndex = 0, nextBreak = -1;
        string style = "\n";
        while (hit >= 0)
        {
            int start = Advance(hit);
            int end = Advance(hit + needle.Length);
            if (!replacement.Contains('\n'))
                Append(replacement);
            else
            {
                if (nextBreak < start)
                {
                    nextBreak = original.AsSpan(start).IndexOfAny('\r', '\n');
                    if (nextBreak < 0)
                    {
                        nextBreak = original.Length;
                        int last = original.AsSpan(0, start).LastIndexOfAny('\r', '\n');
                        if (last > 0 && original[last] == '\n' && original[last - 1] == '\r')
                            last--;
                        if (last >= 0)
                            style = Ending(last);
                    }
                    else
                    {
                        nextBreak += start;
                        style = Ending(nextBreak);
                    }
                }
                int previous = 0, cursor = start;
                for (int i = 0; i < replacement.Length; i++)
                {
                    if (replacement[i] != '\n')
                        continue;
                    Append(replacement.AsSpan(previous, i - previous));
                    if (positional)
                    {
                        cursor += original.AsSpan(cursor, end - cursor).IndexOfAny('\r', '\n');
                        var ending = Ending(cursor);
                        Append(ending);
                        cursor += ending.Length;
                    }
                    else
                        Append(style);
                    previous = i + 1;
                }
                Append(replacement.AsSpan(previous));
            }
            hit = normalized.IndexOf(needle, normalizedIndex, StringComparison.Ordinal);
        }
        Append(original.AsSpan(sourceIndex));
        return result.ToString();

        string Ending(int index) => original[index] == '\n' ? "\n"
            : index + 1 < original.Length && original[index + 1] == '\n' ? "\r\n" : "\r";

        int Advance(int target)
        {
            int before = sourceIndex;
            while (normalizedIndex < target)
            {
                if (original[sourceIndex++] == '\r' && sourceIndex < original.Length && original[sourceIndex] == '\n')
                    sourceIndex++;
                normalizedIndex++;
            }
            if (target == hit)
                Append(original.AsSpan(before, sourceIndex - before));
            return sourceIndex;
        }

        void Append(ReadOnlySpan<char> span)
        {
            if (result.Length + (long)span.Length > limit)
                throw new IOException("The edited text would exceed the size limit.");
            // A lone CR adjacent to a new LF would otherwise coalesce into one line break.
            if (span.StartsWith("\n") && result.Length > 0 && result[^1] == '\r')
                result.Append('\n');
            result.Append(span);
        }
    }
}
