using System.Text;

namespace QwenPaw.Visual;

internal static class VisualFacts
{
    internal static string Collect(IEnumerable<VisualSource> sources, CancellationToken token)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        int remaining = 262_144;
        foreach (var source in sources)
        {
            string body = source.Text;
            int length = Math.Min(remaining, body.Length);
            remaining -= length;
            for (int i = 0; i < length && counts.Count < 2048;)
            {
                token.ThrowIfCancellationRequested();
                if (!Part(body[i])) { i++; continue; }
                int first = i++;
                while (i < length && Part(body[i])) i++;
                if (i - first is < 3 or > 160) continue;
                string item = body[first..i].Trim('.', ',', ':', '=');
                if (item.Length < 3 || !(item.Any(char.IsAsciiDigit) || item.Contains('@') || item.Contains('_') ||
                    item.StartsWith("--", StringComparison.Ordinal) || item.Contains('/') || item.Contains('.') ||
                    item.Length >= 8 && item.Skip(1).Any(char.IsAsciiLetterUpper)))
                    continue;
                counts[item] = counts.GetValueOrDefault(item) + 1;
            }
            if (remaining <= 0 || counts.Count >= 2048) break;
        }
        if (counts.Count == 0) return "";
        var text = new StringBuilder("\nExact strings from earlier messages, for reference only:\n");
        int count = 0, urls = 0;
        foreach (var item in counts.Keys.OrderBy(Priority).ThenByDescending(s => counts[s])
            .ThenByDescending(s => s.Length).ThenBy(s => s, StringComparer.Ordinal))
        {
            if (text.Length + item.Length > 4096 || count >= 96) break;
            if (item.Contains("://") && ++urls > 8) continue;
            if (count++ > 0) text.Append(" | ");
            text.Append(item);
            if (counts[item] > 1) text.Append(" (×").Append(counts[item]).Append(')');
        }
        return text.ToString();
    }

    private static int Priority(string value) =>
        value.Contains("://") ? 3 : value.Contains('@') || value.Any(char.IsAsciiDigit) || value.StartsWith("--", StringComparison.Ordinal) ? 1 : 2;

    private static bool Part(char c) => char.IsAsciiLetterOrDigit(c) ||
        c is '-' or '_' or '@' or '=' or '/' or '\\' or ':' or '$' or '€' or '£' or '.' or ',' or '+' or '%';
}
