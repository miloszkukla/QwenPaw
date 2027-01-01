using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace QwenPaw.Core;

/// <summary>Local provenance for split transcript calls. Verify all parts again before replay or retry.</summary>
public sealed record TranscriptToolGroup(Guid Id, int Calls, int Index)
{
    public const int MaxCalls = 64;
    public const int MaxBytes = 16_000_000;

    public static bool TryCombine(IReadOnlyList<ChatMessage> parts, [NotNullWhen(true)] out ChatMessage? combined)
    {
        combined = null;
        if (parts.Count < 4 || parts[0].TranscriptGroup is not { } group ||
            group.Id == Guid.Empty || group.Calls is < 2 or > MaxCalls || parts.Count != 2 * group.Calls)
            return false;
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Dictionary<string, string>(StringComparer.Ordinal);
        var calls = new ToolCall[group.Calls];
        long bytes = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            var part = parts[i];
            if (part.TranscriptGroup is not { } marker || marker.Id != group.Id || marker.Index != i ||
                marker.Calls != group.Calls || part.IsPartial || part.Attachments != null || part.Reasoning != null ||
                part.ContextTag != null || part.LocalAnswerPrefix != null || !Valid(part.Id) || !ids.Add(part.Id))
                return false;
            if (i < group.Calls)
            {
                if (part is not { Role: Role.Assistant, ToolCalls: [var call], Text: "", IsError: false,
                        ToolCallId: null, ToolName: null } || call == null || !Valid(call.Id) || !Valid(call.Name) ||
                    call.Arguments == null || call.ThoughtSignature != null || !pending.TryAdd(call.Id, call.Name))
                    return false;
                calls[i] = call;
            }
            else if (part.Role != Role.Tool || part.ToolCalls != null || part.ToolCallId == null ||
                !pending.Remove(part.ToolCallId, out var name) || part.ToolName != name || part.Text == null)
                return false;
            bytes += BodyBytes(part);
            if (bytes > MaxBytes) return false;
        }
        combined = parts[0] with { ToolCalls = calls, TranscriptGroup = null };
        return pending.Count == 0;
    }

    private static bool Valid(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 512 && !value.Any(char.IsControl);

    public static long BodyBytes(ChatMessage part) =>
        Encoding.UTF8.GetByteCount(part.Text ?? "") +
        (part.ToolCalls?.Sum(call => (long)Encoding.UTF8.GetByteCount(call?.Arguments ?? "")) ?? 0);

    // Keep storage and recall in public order. Only the model view combines
    // calls. A truncated group cannot turn into a smaller successful exchange.
    // A null boundary interrupts any pending unmarked exchange. Otherwise a
    // rejected group could make two unrelated rows appear adjacent.
    public static IEnumerable<HistoryRow?> Project(IEnumerable<HistoryRow> rows, CancellationToken token = default,
        bool newestFirst = false)
    {
        var batch = new List<HistoryRow>();
        Guid? id = null;
        long bytes = 0;
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var marker = row.Message.Role is Role.Assistant or Role.Tool ? row.Message.TranscriptGroup : null;
            if (id != marker?.Id)
            {
                foreach (var item in Flush()) yield return item;
                batch.Clear();
                bytes = 0;
                id = marker?.Id;
            }
            if (marker == null)
                yield return row.Message.TranscriptGroup == null ? row :
                    row with { Message = row.Message with { TranscriptGroup = null } };
            else if (bytes <= MaxBytes)
            {
                bytes += BodyBytes(row.Message);
                if (batch.Count >= 2 * MaxCalls) bytes = MaxBytes + 1;
                if (bytes <= MaxBytes) batch.Add(row);
            }
        }
        foreach (var item in Flush()) yield return item;

        IEnumerable<HistoryRow?> Flush()
        {
            if (id == null) yield break;
            if (newestFirst) batch.Reverse();
            if (bytes > MaxBytes || !TryCombine(batch.Select(row => row.Message).ToArray(), out var combined))
            {
                yield return null;
                yield break;
            }
            int width = batch.Count / 2;
            var call = new HistoryRow(batch[width - 1].Seq, combined) { SourceCount = width };
            if (!newestFirst) yield return call;
            for (int offset = 0; offset < width; offset++)
            {
                int i = newestFirst ? batch.Count - 1 - offset : width + offset;
                yield return batch[i] with { Message = batch[i].Message with { TranscriptGroup = null } };
            }
            if (newestFirst) yield return call;
        }
    }
}
