using System.Text.Json;
using System.Text.RegularExpressions;

namespace QwenPaw.Market;

/// <summary>Reads only the fixed table format of the rule files embedded at build time.</summary>
internal sealed record SkillSignature(
    string Id, string Category, SkillSeverity Severity, string[] Types,
    Regex Pattern, Regex? Exclude, string Message, string Remediation)
{
    internal static readonly SkillSignature[] All = Load().ToArray();

    // Keep short skill previews cheap in a fresh CLI process. For large documents
    // amortize compilation across scans without changing the pattern or its deadline.
    private readonly Lazy<Regex> _large = new(() =>
    {
        var regex = new Regex(Pattern.ToString(), Pattern.Options | RegexOptions.Compiled, Pattern.MatchTimeout);
        // The compiled runner is JIT-compiled on first use. Empty input can skip that work.
        // Prime it with fixed, public text before timing any untrusted document.
        const string sample = "# Instructions\nRead the document and give the user a short summary of the key points.\n";
        try { _ = regex.EnumerateMatches(sample.AsSpan()).MoveNext(); }
        catch (RegexMatchTimeoutException)
        {
            // Only the sample timed out. Never cache that failure or skip the actual scan.
        }
        return regex;
    });

    internal Regex ForLength(int length) => length < 32 * 1024 ? Pattern : _large.Value;

    private static IEnumerable<SkillSignature> Load()
    {
        var assembly = typeof(SkillSignature).Assembly;
        var ids = new HashSet<string>();
        foreach (var resource in assembly.GetManifestResourceNames().Order(StringComparer.Ordinal))
        {
            if (!resource.Replace('\\', '/').StartsWith("Signatures/", StringComparison.Ordinal))
                continue;
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            var fields = new Dictionary<string, string>();
            var include = new List<string>();
            var exclude = new List<string>();
            List<string>? patterns = null;
            while (reader.ReadLine() is { } raw)
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;
                if (line.StartsWith("- id: ", StringComparison.Ordinal))
                {
                    if (fields.Count > 0)
                        yield return Build();
                    fields.Clear();
                    include.Clear();
                    exclude.Clear();
                    line = line[2..];
                }
                if (line.StartsWith("- ", StringComparison.Ordinal) && patterns != null)
                {
                    patterns.Add(Quoted(line[2..]));
                    continue;
                }
                int colon = line.IndexOf(':');
                if (colon < 1)
                    throw new InvalidDataException("Malformed embedded skill rule.");
                string key = line[..colon];
                patterns = key switch { "patterns" => include, "exclude_patterns" => exclude, _ => null };
                if (patterns == null)
                    fields.Add(key, line[(colon + 1)..].Trim());
            }
            if (fields.Count > 0)
                yield return Build();

            SkillSignature Build()
            {
                string id = fields["id"];
                if (!ids.Add(id) || fields.Count != 6 || include.Count == 0)
                    throw new InvalidDataException("Duplicate or incomplete embedded skill rule.");
                return new(id, fields["category"], Enum.Parse<SkillSeverity>(fields["severity"], true),
                    fields["file_types"].Trim('[', ']').Split(',', StringSplitOptions.TrimEntries),
                    Compile(include), exclude.Count == 0 ? null : Compile(exclude),
                    Quoted(fields["description"]), Quoted(fields["remediation"]));
            }
        }
        if (ids.Count < 42)
            throw new InvalidDataException("The built-in skill signature set is incomplete.");
    }

    private static string Quoted(string value)
    {
        if (value is ['\'', .., '\''])
            return value[1..^1].Replace("''", "'");
        int end = value.LastIndexOf('"');
        if (value.Length < 2 || value[0] != '"' || end <= 0 ||
            value[(end + 1)..].Trim() is [not '#', ..])
            throw new InvalidDataException("Unsupported syntax in a built-in skill rule.");
        return JsonSerializer.Deserialize<string>(value[..(end + 1)])!;
    }

    private static Regex Compile(List<string> patterns) =>
        new(string.Join('|', patterns.Select(pattern => $"(?:{pattern})")),
            RegexOptions.CultureInvariant | RegexOptions.Multiline, TimeSpan.FromMilliseconds(150));
}
