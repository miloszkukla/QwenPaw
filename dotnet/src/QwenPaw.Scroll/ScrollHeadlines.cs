using System.Text.RegularExpressions;

namespace QwenPaw.Scroll;

/// <summary>Separate Scroll protocol lines from Markdown without changing the saved model response.</summary>
public static partial class ScrollHeadlines
{
    [GeneratedRegex(@"^[^⟦〚⟧〛]*[⟧〛][^⟦〚⟧〛]+[⟦〚]", RegexOptions.NonBacktracking)]
    private static partial Regex Expressions();

    [GeneratedRegex(@"<!--[ \t]*[⟦〚].*?(?:[⟧〛][ \t]*-->|\z)", RegexOptions.NonBacktracking)]
    private static partial Regex Legacy();

    [GeneratedRegex(@"<(?:!(?:-(?:-[ \t]*)?)?)?\z", RegexOptions.NonBacktracking)]
    private static partial Regex PendingComment();

    public static (string Text, string? Headline) Split(string text, bool partial = false)
    {
        if (text.AsSpan().IndexOfAny('⟦', '〚') < 0 && (!partial || !text.Contains('<'))) return (text, null);
        var lines = text.Split('\n');
        string? headline = null;
        bool changed = false;
        int length = 0, fence = 0;
        char delimiter = default;

        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var left = line.AsSpan().TrimStart(" \t");
            if (left is ['\x60' or '~', ..])
            {
                int run = 1;
                while (run < left.Length && left[run] == left[0]) run++;
                if (run >= 3)
                {
                    if (fence == 0 && (left[0] != '\x60' || !left[run..].Contains('\x60')))
                        (fence, delimiter) = (run, left[0]);
                    else if (delimiter == left[0] && run >= fence && left[run..].Trim().IsEmpty)
                        fence = 0;
                    lines[length++] = line;
                    continue;
                }
            }
            if (fence != 0 || left.IsEmpty) { lines[length++] = line; continue; }

            bool pending = partial && i == lines.Length - 1;
            var candidate = left.TrimEnd(" \t\r");
            if (candidate.StartsWith("<!--", StringComparison.Ordinal)) candidate = candidate[4..].TrimStart(" \t");
            if (candidate.EndsWith("-->", StringComparison.Ordinal)) candidate = candidate[..^3].TrimEnd(" \t");
            if (candidate is ['⟦' or '〚', .., '⟧' or '〛'])
            {
                var value = candidate[1..^1];
                if (!Expressions().IsMatch(value))
                {
                    value = value.Trim();
                    if (headline == null && !value.IsEmpty)
                    {
                        int n = 0, count = 0;
                        foreach (var rune in value.EnumerateRunes())
                        {
                            if (++count > 2000) break;
                            n += rune.Utf16SequenceLength;
                        }
                        headline = value[..n].ToString();
                    }
                    changed = true;
                    continue;
                }
            }

            // Incomplete streaming markers and truncated protocol output must
            // never leak into a later line, command stream or notification.
            if (left is ['⟦' or '〚', ..] && (pending || left.IndexOfAny('⟧', '〛') < 0))
            {
                changed = true;
                continue;
            }

            var visible = line.Contains("<!--", StringComparison.Ordinal) ? Legacy().Replace(line, "") : line;
            if (pending && visible.Contains('<')) visible = PendingComment().Replace(visible, "");
            if (visible != line) changed = true;
            if (visible.Length > 0) lines[length++] = visible;
        }
        return (changed ? string.Join('\n', lines, 0, length).TrimEnd('\r', '\n') : text, headline);
    }
}
