using System.Globalization;

namespace QwenPaw.Storage;

internal static class MessageSnippet
{
    internal static (string Text, int MatchStart) Create(string text, int match, int length, CancellationToken token)
    {
        int width = Math.Max(168, length + 24);
        if (text.Length <= width) return (text, match);

        int target = Math.Clamp(match - (width - length) / 2, 0, text.Length - width);
        // Keep the entire match, align both edges to grapheme boundaries and avoid allocating an
        // array of character offsets proportional to the size of a long response.
        int position = target > 0 && char.IsAscii(text[target - 1]) && char.IsAsciiLetterOrDigit(text[target])
            ? target : 0;
        int from = 0, to = 0, matchFrom = 0, matchTo = 0;
        int steps = 0;
        while (true)
        {
            if ((steps++ & 1023) == 0) token.ThrowIfCancellationRequested();
            if (position <= match)
            {
                if (from < target) from = position;
                matchFrom = position;
            }
            if (position >= match + length)
            {
                if (matchTo == 0) matchTo = position;
                if (position <= target + width || to == 0) to = position;
                if (position >= target + width) break;
            }
            position += StringInfo.GetNextTextElementLength(text.AsSpan(position));
        }

        if (to - from > width)
        {
            from = matchFrom;
            to = matchTo;
            // A single text element can contain arbitrarily many combining marks. Keep just the
            // matched Unicode scalars when even that element would exceed the display budget.
            if (to - from > width) (from, to) = (match, match + length);
        }
        string prefix = from == 0 ? "" : "…";
        return (string.Concat(prefix, text.AsSpan(from, to - from), to == text.Length ? "" : "…"),
            prefix.Length + match - from);
    }
}
