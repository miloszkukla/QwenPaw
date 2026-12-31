using System.Globalization;
using System.Text;

namespace QwenPaw.Documents;

internal static class TextLayout
{
    // Conservative em widths for wrapping live text. The slide app can shrink to fit if it substitutes fonts.
    internal static IEnumerable<string> Wrap(string text, double width)
    {
        foreach (var paragraph in text.ReplaceLineEndings("\n").Replace("\t", "    ").Split('\n'))
        {
            if (paragraph.Length == 0) { yield return ""; continue; }
            int start = 0;
            while (start < paragraph.Length)
            {
                double used = 0;
                int end = start, boundary = -1;
                while (end < paragraph.Length)
                {
                    Rune rune = Rune.GetRuneAt(paragraph, end);
                    double size = rune.Value switch
                    {
                        > 0x2e7f => 1.08,
                        'i' or 'l' or 'I' or '.' or ',' or ' ' or '!' => 0.32,
                        'W' or 'M' or 'm' or 'w' or '@' => 1.02,
                        _ => Rune.GetUnicodeCategory(rune) == UnicodeCategory.UppercaseLetter ? 0.78 : 0.64
                    };
                    if (used + size > width && end > start) break;
                    used += size;
                    end += rune.Utf16SequenceLength;
                    if (Rune.IsWhiteSpace(rune)) boundary = end;
                }
                if (end < paragraph.Length && boundary > start) end = boundary;
                yield return paragraph[start..end].TrimEnd();
                start = end;
            }
        }
    }
}
