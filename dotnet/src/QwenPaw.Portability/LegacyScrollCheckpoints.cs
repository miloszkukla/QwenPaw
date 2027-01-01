using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using QwenPaw.Core;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Portability;

/// <summary>Reconstruct an archive only from a reviewed, internally consistent history and saved tail.</summary>
internal sealed partial class LegacyScrollCheckpoints(List<string>? restored, CancellationToken token)
{
    internal int Resumed { get; private set; }
    internal int Skipped { get; private set; }

    internal string? Restore(ChatSpec chat, string session, JsonElement agent, IReadOnlyList<LegacyScrollRow>? rows)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var scroll = agent.GetProperty("scroll");
            var directory = scroll.GetProperty("index");
            var tiers = directory.TryGetProperty("tiers", out var current) ? current : directory.GetProperty("levels");
            if (tiers.GetArrayLength() == 0 &&
                (!scroll.TryGetProperty("continuation_summary", out var empty) || empty.ValueKind == JsonValueKind.Null))
                return null;

            Require(rows != null && chat.Source == "chat" && directory.GetProperty("session_id").GetString() == session &&
                directory.GetProperty("agent_id").GetString() == chat.AgentId);
            Require(!scroll.GetProperty("summary_update_failed").GetBoolean());
            if (rows.Any(r => r.Projection != null)) CheckProjection(rows);
            var native = rows.Select(r => r.Native).ToArray();
            Require(ScrollContextManager.CompleteRows(native, token).SequenceEqual(native));
            var index = RebuildIndex(tiers, rows, native, out int live);
            var context = agent.GetProperty("state").GetProperty("context");
            var banner = CheckLiveSuffix(context, scroll, rows, live);
            var summary = ReadSummary(scroll.GetProperty("continuation_summary"), rows, live, banner);
            var state = new ScrollState
            {
                Index = index, Through = native[live - 1].Seq,
                EvictedRows = rows.Take(live).Sum(r => r.Projection?.Messages.Length ?? 1), Summary = summary
            };
            var serialized = JsonSerializer.Serialize(state);
            Require(serialized.Length <= 4_000_000);
            restored?.Add(Transfer.Hash(JsonSerializer.SerializeToUtf8Bytes(new
            {
                chat.AgentId, chat.Id, State = Transfer.Hash(serialized)
            })));
            Resumed++;
            return serialized;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or JsonException or
            KeyNotFoundException or FormatException or ArgumentException or OverflowException or RegexMatchTimeoutException)
        {
            // The original conversation still imports in full. Do not copy checkpoint data into diagnostics.
            Skipped++;
            return null;
        }
    }

    private static void Require([DoesNotReturnIf(false)] bool valid)
    {
        if (!valid) throw new InvalidDataException("Unverified legacy Scroll checkpoint.");
    }

    private static string Text(JsonElement element, string property)
    {
        string? value = element.GetProperty(property).GetString();
        Require(!string.IsNullOrWhiteSpace(value) && value.Length <= 32_000 && !value.Any(char.IsControl));
        return value;
    }

    private static void Span(JsonElement span, long lo, long hi)
    {
        Require(span.GetArrayLength() == 2 && span[0].GetInt64() == lo && span[1].GetInt64() == hi);
    }

    private void CheckProjection(IReadOnlyList<LegacyScrollRow> rows)
    {
        var display = new List<HistoryRow>(rows.Count);
        foreach (var row in rows)
        {
            token.ThrowIfCancellationRequested();
            var projection = row.Projection;
            Require(projection != null && projection.Messages.Length is > 0 and <= TranscriptToolGroup.MaxCalls + 1);
            var message = row.Native.Message;
            var visible = projection.Messages[0].Message;
            Require(message.Role == visible.Role && row.Native.Seq == projection.Messages[^1].Seq);
            if (message.Role == Role.Assistant && projection.Headline is { Length: > 0 } label)
            {
                // Only an exact, standalone trailing milestone may be absent
                // from the public transcript. Never import hidden prose.
                Require(projection.Messages.Length == 1 && message.ToolCalls == null &&
                    message.Text == visible.Text + "\n⟦ " + label + " ⟧" &&
                    ScrollHeadlines.Split(message.Text) == (visible.Text, label));
            }
            else
                Require(projection.Headline == null && message.Text == visible.Text &&
                    (message.Role != Role.Assistant || ScrollHeadlines.Split(message.Text).Headline == null));
            display.AddRange(projection.Messages);
        }
        Require(ScrollContextManager.CompleteRows(display, token).Sum(row => row.SourceCount) == display.Count);
    }

    private string CheckLiveSuffix(JsonElement context, JsonElement scroll, IReadOnlyList<LegacyScrollRow> rows, int live)
    {
        Require(context.GetArrayLength() is >= 2 and <= 4096);
        var memory = context[0];
        var ids = scroll.GetProperty("synthetic_ids");
        var content = memory.GetProperty("content");
        Require(memory.GetProperty("role").GetString() == "user" && memory.GetProperty("name").GetString() == "memory" &&
            memory.GetProperty("metadata").GetProperty("qwenpaw_tag").GetString() == "scroll_memory" &&
            ids.GetArrayLength() == 1 && Text(memory, "id") == ids[0].GetString() &&
            content.GetArrayLength() == 1 && content[0].GetProperty("type").GetString() == "text");
        string? banner = content[0].GetProperty("text").GetString();
        Require(banner is { Length: <= 1_000_000 } && banner.StartsWith("<system-info>", StringComparison.Ordinal) &&
            banner.EndsWith("</system-info>", StringComparison.Ordinal) &&
            banner.Contains("[context compressed]", StringComparison.Ordinal) &&
            banner.Contains("END OF ARCHIVED INDEX", StringComparison.Ordinal));

        var positions = Positions(scroll.GetProperty("seq_by_id"), 4096);
        var tools = Positions(scroll.GetProperty("seq_by_tcid"), 100_000);
        int next = live;
        for (int i = 1; i < context.GetArrayLength(); i++)
        {
            token.ThrowIfCancellationRequested();
            var item = context[i];
            Require(item.GetProperty("role").GetString() is "user" or "assistant" && next < rows.Count);
            var key = item.GetProperty("role").GetString() == "assistant" &&
                item.TryGetProperty("metadata", out var metadata) && metadata.ValueKind == JsonValueKind.Object &&
                metadata.TryGetProperty("qwenpaw_reply_segment_id", out var segment)
                ? segment.GetString() : Text(item, "id");
            Require(!string.IsNullOrWhiteSpace(key) && key != ids[0].GetString() && key == rows[next].Native.Message.Id);
            Require(positions.Remove(key, out var span));
            var blocks = item.GetProperty("content");
            Require(blocks.GetArrayLength() is > 0 and <= 1024);
            foreach (var block in blocks.EnumerateArray())
                Require(block.GetProperty("type").GetString() is "text" or "tool_call" or "tool_result");

            int first = next;
            foreach (var saved in PawStore.DecodeSessionMessage(item))
            {
                Require(next < rows.Count);
                var actual = rows[next].Native.Message;
                Require(saved.Role == actual.Role && saved.Text == actual.Text && saved.ContextTag == actual.ContextTag &&
                    saved.ToolCallId == actual.ToolCallId && saved.ToolName == actual.ToolName && saved.IsError == actual.IsError &&
                    saved.Attachments == null && (saved.ToolCalls ?? []).SequenceEqual(actual.ToolCalls ?? []));
                if (saved.Role == Role.Tool)
                    Require(saved.ToolCallId != null && saved.ToolCallId == actual.Id &&
                        tools.Remove(saved.ToolCallId, out var tool) && tool.GetInt64() == rows[next].Source);
                next++;
            }
            Require(next > first);
            Span(span, rows[first].Source, rows[next - 1].Source);
        }
        Require(next == rows.Count && positions.Count == 0 && tools.Count == 0);
        return banner;
    }

    private static Dictionary<string, JsonElement> Positions(JsonElement map, int limit)
    {
        var entries = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var item in map.EnumerateObject())
            Require(entries.Count < limit && item.Name.Length is > 0 and <= 512 && entries.TryAdd(item.Name, item.Value));
        return entries;
    }

    private ContinuationSummary ReadSummary(JsonElement summary, IReadOnlyList<LegacyScrollRow> rows, int live, string banner)
    {
        long lo = rows[0].Source, hi = rows[live - 1].Source;
        Require(summary.GetProperty("version").GetInt32() == 1);
        Span(summary.GetProperty("covered_seq"), lo, hi);
        var text = new StringBuilder("## Active Task\n").Append(Text(summary, "active_task"))
            .Append("\nStatus: ").Append(Text(summary, "status"));
        int count = 0;
        foreach (var (name, heading) in Sections)
        {
            var entries = summary.GetProperty(name);
            text.Append("\n\n## ").Append(heading);
            if (entries.GetArrayLength() == 0) text.Append("\n(none)");
            foreach (var item in entries.EnumerateArray())
            {
                var sources = item.GetProperty("sources");
                Require(++count <= 100 && sources.GetArrayLength() == 1);
                var source = sources[0];
                Require(source.GetProperty("type").GetString() == "seq" && source.GetProperty("lo").GetInt64() == lo &&
                    source.GetProperty("hi").GetInt64() == hi &&
                    (!source.TryGetProperty("value", out var value) || value.ValueKind == JsonValueKind.Null));
                text.Append("\n- ").Append(Text(item, "text"));
                Require(text.Length <= 32_000);
            }
        }
        string markdown = text.ToString();
        int background = banner.IndexOf("[archived task state]", StringComparison.Ordinal);
        Require(background >= 0);
        int range = banner.IndexOf(FormattableString.Invariant($"sequence range {lo}–{hi}."), background, StringComparison.Ordinal);
        Require(range > background && banner.IndexOf("\n\n" + markdown + "\n", range, StringComparison.Ordinal) > range);
        Require(!markdown.Contains("system-info", StringComparison.OrdinalIgnoreCase));
        var evidence = new StringBuilder();
        for (int i = 0; i < live && evidence.Length < 1_000_000; i++)
        {
            token.ThrowIfCancellationRequested();
            string body = rows[i].Native.Message.Text;
            evidence.Append(body.AsSpan(0, Math.Min(body.Length, 1_000_000 - evidence.Length))).Append('\n');
        }
        Require(ContinuationSummary.Validate(markdown, evidence.ToString(), QwenTokenCounter.Instance) == null);
        return new(rows[0].Native.Seq, rows[live - 1].Native.Seq, markdown) { Imported = true };
    }

    private static readonly (string Name, string Heading)[] Sections =
    [
        ("current_state", "Current State"), ("constraints", "Constraints"),
        ("decisions", "Decisions"), ("open_work", "Open Work")
    ];
}
