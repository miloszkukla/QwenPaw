using System.Diagnostics;
using System.Globalization;
using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Workspace;

public sealed partial class WorkspaceService
{
    private const int MaxScrollChars = 1_000_000;
    private const string ScrollTruncated = "\n[Output truncated.]";

    /// <summary>After the same host approval, capture a larger result for native Scroll archival.</summary>
    public Task<ChatMessage> ExecuteForScrollAsync(ToolCall call, CancellationToken cancellationToken = default) =>
        call.Name is "read_file" or "execute_shell_command"
            ? ExecuteCoreAsync(call, null, true, cancellationToken)
            : ExecuteAsync(call, cancellationToken);

    private string ReadScrollLines(string path, int start, int? end, CancellationToken token)
    {
        // Decode and review the complete guarded file before selecting any range.
        string text = WorkspaceText.Lines(ReadText(path, token));
        token.ThrowIfCancellationRequested();
        start = Math.Max(1, start);
        int last = end ?? int.MaxValue;
        int line = 1, first = start == 1 ? 0 : -1, after = text.Length;
        for (int i = 0; i < text.Length; i++)
        {
            if ((i & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
            if (text[i] != '\n') continue;
            if (line == last && start <= last)
            {
                after = i;
                break;
            }
            if (++line == start) first = i + 1;
        }
        if (first < 0 || start > last)
            throw new ArgumentException($"Requested range is outside this file's {line} lines.");

        var selected = text.AsSpan(first, after - first);
        if (selected.Length <= MaxScrollChars)
        {
            if (after == text.Length) return selected.ToString();
            string more = $"\n[Continue with start_line={last + 1}.]";
            return selected.Length + more.Length <= MaxScrollChars ? string.Concat(selected, more) : selected.ToString();
        }

        // Prefer a complete line and a usable continuation when the next line fits in one call.
        const int room = MaxScrollChars - 64;
        int newline = selected[..room].LastIndexOf('\n');
        if (newline >= 0)
        {
            var following = selected[(newline + 1)..];
            if (following.Length <= room || following[..room].Contains('\n'))
            {
                int next = start + selected[..(newline + 1)].Count('\n');
                return string.Concat(selected[..newline], $"\n[Output truncated. Continue with start_line={next}.]");
            }
        }
        return ScrollClip(selected, MaxScrollChars, token);
    }

    private static string ScrollClip(ReadOnlySpan<char> text, int limit, CancellationToken token)
    {
        if (text.Length <= limit) return text.ToString();
        int boundary = limit - ScrollTruncated.Length;
        // Handle surrogate pairs, combining marks, emoji sequences and CRLF as whole text elements.
        if (!char.IsAscii(text[boundary - 1]) || !char.IsAscii(text[boundary]) ||
            text[boundary - 1] == '\r' && text[boundary] == '\n')
        {
            int position = 0;
            while (position < boundary)
            {
                if ((position & 0xFFFF) == 0) token.ThrowIfCancellationRequested();
                int next = position + StringInfo.GetNextTextElementLength(text[position..]);
                if (next > boundary) break;
                position = next;
            }
            boundary = position;
        }
        token.ThrowIfCancellationRequested();
        return string.Concat(text[..boundary], ScrollTruncated);
    }

    private sealed record ScrollStream(string Text, bool Sensitive);

    private static async Task<ScrollStream> DrainScrollAsync(StreamReader reader, CancellationToken token)
    {
        const int overlap = 1024;
        var buffer = new char[32 * 1024 + overlap];
        var retained = new StringBuilder();
        bool sensitive = false;
        int carry = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            int count = await reader.ReadBlockAsync(buffer.AsMemory(carry), token).ConfigureAwait(false);
            if (count == 0) break;
            if (sensitive) continue;
            int take = Math.Min(MaxScrollChars - retained.Length, count);
            retained.Append(buffer, carry, take);
            // Review overflow too, including patterns crossing the capture or read boundary.
            if (take < count && WorkspaceText.ContainsCredentials(buffer.AsSpan(0, carry + count)))
            {
                sensitive = true;
                continue;
            }
            int tail = Math.Min(overlap, carry + count);
            buffer.AsSpan(carry + count - tail, tail).CopyTo(buffer);
            carry = tail;
        }
        token.ThrowIfCancellationRequested();
        if (sensitive) return new("", true);
        if (retained.Length != 0 && char.IsHighSurrogate(retained[^1])) retained.Length--;
        string text = retained.ToString();
        return WorkspaceText.ContainsCredentials(text) ? new("", true) : new(text, false);
    }

    private static async Task<(string Text, bool Error)> CaptureScrollAsync(Process process, CancellationToken token)
    {
        var stdout = DrainScrollAsync(process.StandardOutput, token);
        var stderr = DrainScrollAsync(process.StandardError, token);
        await Task.WhenAll(process.WaitForExitAsync(token), stdout, stderr).ConfigureAwait(false);
        var output = await stdout.ConfigureAwait(false);
        var errors = await stderr.ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        const string withheld = "Command output appears to contain credentials and was withheld.";
        if (output.Sensitive || errors.Sensitive) return (withheld, true);

        // A quiet stream gives its unused space to the other. Each capture is at least
        // as large as the entire result budget, so a dropped tail always triggers a marker.
        string header = $"Exit code {process.ExitCode}\n";
        string separator = errors.Text.Length == 0 ? "" : "\nStandard error\n";
        int room = MaxScrollChars - header.Length - separator.Length;
        int errorLimit = Math.Min(errors.Text.Length, room - Math.Min(output.Text.Length, room / 2));
        string result = string.Concat(header, ScrollClip(output.Text, room - errorLimit, token),
            separator, ScrollClip(errors.Text, errorLimit, token));
        bool sensitive = WorkspaceText.ContainsCredentials(result);
        token.ThrowIfCancellationRequested();
        return sensitive ? (withheld, true) : (result, process.ExitCode != 0);
    }
}
