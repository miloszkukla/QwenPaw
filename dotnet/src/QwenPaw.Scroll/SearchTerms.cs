using System.Text;
using System.Text.RegularExpressions;

namespace QwenPaw.Scroll;

public sealed partial class RecallHistory
{
    // Match the word tokenizer and uppercase operators used by upstream memoryspace.
    // Malformed expressions fall back to literal terms, never an empty OR arm.
    [GeneratedRegex(@"\w+", RegexOptions.CultureInvariant)]
    private static partial Regex Words();

    private static List<List<(string Term, bool Negative)>> SearchTerms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];
        // unicode61 has no CJK word segmentation. Match each whitespace-delimited
        // term literally, including punctuation such as percent or backslash.
        bool literalTerms = query.EnumerateRunes().Any(r => r.Value is
            >= 0x3040 and <= 0x30ff or >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or
            >= 0xac00 and <= 0xd7af or >= 0xf900 and <= 0xfaff or >= 0x20000 and <= 0x2fa1f);
        var raw = query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        List<List<(string, bool)>> Literal() => [raw.Select(word => (word, false)).ToList()];
        List<List<(string, bool)>> groups = [[]];
        bool needTerm = true, negative = false;
        foreach (var token in raw)
        {
            if (token == "OR" || !literalTerms && token is "AND" or "NOT")
            {
                if (needTerm) return Literal();
                if (token == "OR") groups.Add([]);
                negative = token == "NOT";
                needTerm = true;
                continue;
            }
            if (literalTerms)
            {
                groups[^1].Add((token, false));
                needTerm = false;
                continue;
            }
            var terms = Words().Matches(token);
            if (terms.Count == 0) return Literal();
            foreach (Match term in terms)
            {
                groups[^1].Add((term.Value, negative));
                negative = false;
                needTerm = false;
            }
        }
        return needTerm ? Literal() : groups;
    }
}
