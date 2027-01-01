using System.Globalization;
using System.Text;

namespace QwenPaw.Tui;

internal readonly record struct TextLine(string Text, int Start, int Width);

// All terminal controls come from the renderer. Transcript, model, file and user text are data.
internal static class TerminalText
{
    internal static string Clean(string value, bool multiline = true, bool review = false)
    {
        var result = new StringBuilder(value.Length);
        foreach (var rune in value.EnumerateRunes())
        {
            if (rune.Value == '\n' && (multiline || !review)) result.Append(multiline ? '\n' : ' ');
            else if (rune.Value == '\t' && !review) result.Append("    ");
            else if (Rune.IsControl(rune) || rune.Value is 0x2028 or 0x2029 ||
                (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format && (review || rune.Value is not (0x200c or 0x200d))))
                result.Append($"\\u{rune.Value:x4}");
            else result.Append(rune);
        }
        return result.ToString();
    }

    private static int Cells(ReadOnlySpan<char> element)
    {
        Rune.DecodeFromUtf16(element, out var first, out _);
        if (element.Contains('\ufe0f')) return 2;
        return first.Value switch
        {
            >= 0x1100 and <= 0x115f or >= 0x2329 and <= 0x232a or
            >= 0x2e80 and <= 0xa4cf or >= 0xac00 and <= 0xd7a3 or
            >= 0xf900 and <= 0xfaff or >= 0xfe10 and <= 0xfe19 or
            >= 0xfe30 and <= 0xfe6f or >= 0xff01 and <= 0xff60 or
            >= 0xffe0 and <= 0xffe6 or >= 0x1f000 and <= 0x1faff or
            >= 0x20000 and <= 0x3fffd => 2,
            _ => 1
        };
    }

    internal static int Width(ReadOnlySpan<char> text)
    {
        var width = 0;
        while (!text.IsEmpty)
        {
            var length = StringInfo.GetNextTextElementLength(text);
            width += Cells(text[..length]);
            text = text[length..];
        }
        return width;
    }

    internal static string Fit(string text, int limit)
    {
        if (limit <= 0) return "";
        text = Clean(text, multiline: false);
        var index = 0;
        var width = 0;
        var cut = 0;
        while (index < text.Length)
        {
            var length = StringInfo.GetNextTextElementLength(text, index);
            width += Cells(text.AsSpan(index, length));
            if (width > limit) return text[..cut] + "…";
            index += length;
            if (width < limit) cut = index;
        }
        return text;
    }

    // The source is normalized before wrapping so character offsets stay meaningful for editing.
    internal static IEnumerable<TextLine> Wrap(string text, int limit, bool cursorSpace = false)
    {
        var start = 0;
        var width = 0;
        for (var index = 0; index < text.Length;)
        {
            if (text[index] == '\n')
            {
                yield return new(text[start..index], start, width);
                start = ++index;
                width = 0;
                continue;
            }

            var length = StringInfo.GetNextTextElementLength(text, index);
            var cells = Cells(text.AsSpan(index, length));
            if (width > 0 && width + cells > limit)
            {
                yield return new(text[start..index], start, width);
                start = index;
                width = 0;
            }
            width += cells;
            index += length;
        }
        yield return new(text[start..], start, width);
        if (width == limit && cursorSpace) yield return new("", text.Length, 0);
    }
}
