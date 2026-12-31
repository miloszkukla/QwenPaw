using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Variables;

/// <summary>One approved child environment. Keep it alive until both captured streams have been redacted.</summary>
public sealed class ShellVariables : IDisposable
{
    private static readonly HashSet<string> BaseNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "LANG", "LC_CTYPE", "LC_ALL", "TMP", "TEMP", "TMPDIR", "SYSTEMROOT", "SYSTEMDRIVE",
        "WINDIR", "COMSPEC", "USERPROFILE", "PATHEXT"
    };

    private readonly Lock gate = new();
    private readonly string[] values;
    private readonly string[] patterns;
    private ProcessStartInfo? target;
    private bool disposed;

    internal ShellVariables(long revision, IEnumerable<VariableState.Entry> selected)
    {
        Revision = revision;
        var entries = selected.ToArray();
        Names = Array.AsReadOnly(entries.Select(e => e.Name).ToArray());
        values = entries.Select(e => Encoding.UTF8.GetString(e.Value)).ToArray();
        var forms = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < entries.Length; i++)
        {
            string value = values[i];
            forms.Add(value);
            forms.Add(Uri.EscapeDataString(value));
            forms.Add(WebUtility.UrlEncode(value));
            forms.Add(JsonSerializer.Serialize(value)[1..^1]);
            string encoded = Convert.ToBase64String(entries[i].Value);
            forms.Add(encoded);
            forms.Add(encoded.TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        }
        patterns = forms.ToArray();
    }

    public long Revision { get; }
    public IReadOnlyList<string> Names { get; }
    public int Count => Names.Count;

    /// <summary>Inject into one prepared child process. Never include a value in command text or arguments.</summary>
    public void ApplyTo(ProcessStartInfo info)
    {
        ArgumentNullException.ThrowIfNull(info);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (target != null) throw new InvalidOperationException("Request fresh shell variables for each process.");
            if (Count == 0) return;
            if (info.UseShellExecute || !info.RedirectStandardOutput || !info.RedirectStandardError ||
                info.Environment.Keys.Any(name => !BaseNames.Contains(name)))
                throw new InvalidOperationException("Prepare a cleared child environment with both output streams redirected.");
            target = info;
            for (int i = 0; i < Count; i++)
                info.Environment.Add(Names[i], values[i]);
        }
    }

    /// <summary>Redact a complete captured stream. Withhold truncated data to avoid leaking a split value.</summary>
    public string Redact(string text, bool truncated = false)
    {
        ArgumentNullException.ThrowIfNull(text);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (Count == 0 || text.Length == 0) return text;
            string hidden = patterns.Any(pattern => "[redacted]".Contains(pattern, StringComparison.Ordinal))
                ? "" : "[redacted]";
            if (truncated || text.Length > 1024 * 1024 || text.Contains("[Output truncated.]", StringComparison.Ordinal) ||
                text.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
                return hidden;

            // Work on original offsets so overlapping or repeated values cannot leak trailing fragments.
            List<(int Start, int End)> ranges = [];
            foreach (string pattern in patterns)
            {
                int offset = 0;
                while (offset < text.Length)
                {
                    int start = text.IndexOf(pattern, offset, StringComparison.Ordinal);
                    if (start < 0) break;
                    if (ranges.Count == 4096) return hidden;
                    ranges.Add((start, start + pattern.Length));
                    offset = start + 1;
                }
            }
            if (ranges.Count == 0) return text;
            if (hidden.Length == 0) return hidden;
            ranges.Sort();
            var clean = new StringBuilder(text.Length);
            int next = 0;
            foreach (var (start, end) in ranges)
            {
                if (start >= next)
                {
                    clean.Append(text.AsSpan(next, start - next));
                    clean.Append(hidden);
                }
                next = Math.Max(next, end);
            }
            clean.Append(text.AsSpan(next));
            return clean.ToString();
        }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (target != null)
            {
                for (int i = 0; i < Count; i++)
                    if (target.Environment.TryGetValue(Names[i], out var value) && ReferenceEquals(value, values[i]))
                        target.Environment.Remove(Names[i]);
                target = null;
            }
            Array.Clear(values);
            Array.Clear(patterns);
        }
    }
}
