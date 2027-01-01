using System.Globalization;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.AgentImport;

internal static partial class QoderReader
{
    internal static void Read(ImportScan scan)
    {
        var index = new Index();
        if (scan.UserData is { } data)
        {
            ReadSchedules(scan, data);
            data.Database("globalStorage/state.vscdb", db => index.Load(scan, db));
        }

        // Only the two documented layouts. Other JSONL files can be internal worker logs.
        var candidates = scan.Home.Directories("projects").SelectMany(project =>
            scan.Home.Files(project + "/transcript", ".jsonl").Select(file => (File: file, Ide: true))
                .Concat(scan.Home.Files(project, ".jsonl").Select(file => (File: file, Ide: false))))
            .Take(10_001).ToArray();
        if (candidates.Length > 10_000) scan.Warn("Reached the Qoder transcript discovery limit.");
        var copies = candidates.Take(10_000).OrderByDescending(x => x.Ide)
            .ThenByDescending(x => x.File.Modified)
            .DistinctBy(x => Path.GetFileName(x.File.Path), StringComparer.Ordinal);
        foreach (var (file, _) in copies)
        {
            scan.Token.ThrowIfCancellationRequested();
            if (ReadTranscript(scan, file, index) is { } conversation)
                scan.Add(conversation);
        }
    }

    private static Conversation? ReadTranscript(ImportScan scan, SourceFile file, Index index)
    {
        string? id = null;
        DateTimeOffset? first = null, last = null;
        List<Dialogue> messages = [];
        int tools = 0, blocks = 0, characters = 0;
        foreach (var row in scan.Home.JsonLines(file.Path))
        {
            var type = Text(row, "type");
            var meta = type == "session_meta" ? Field(Field(row, "data"), "content") : default;
            var message = Field(row, "message");
            if (Worker(row) || Worker(meta) || Worker(message)) return null;
            if (!MatchId(row, ref id) || !MatchId(meta, ref id) || !MatchId(message, ref id))
            {
                scan.Warn("Skipped a Qoder transcript with invalid or conflicting session identifiers.");
                return null;
            }

            var at = Timestamp(Field(row, "timestamp"));
            if (at is not null)
            {
                if (first is null || at < first) first = at;
                if (last is null || at > last) last = at;
            }

            var role = Text(message, "role");
            if (type != null && role != null && type != role) continue;
            role ??= type;
            if (role is not ("user" or "assistant") || Hidden(row) || Hidden(message)) continue;
            var content = Field(message, "content");
            string? text = null;
            if (content.ValueKind == JsonValueKind.String)
            {
                blocks++;
                text = StringValue(content);
            }
            else if (content.ValueKind == JsonValueKind.Array)
            {
                var visible = new StringBuilder();
                foreach (var block in content.EnumerateArray())
                {
                    if (++blocks > 50_000) break;
                    if ((blocks & 255) == 0) scan.Token.ThrowIfCancellationRequested();
                    switch (Text(block, "type"))
                    {
                        case "text" when !Hidden(block) && Text(block, "text") is { } part:
                            if (visible.Length > 0) visible.Append('\n');
                            visible.Append(part);
                            break;
                        case "tool_use" or "tool_result":
                            tools++;
                            break;
                    }
                }
                text = visible.ToString();
            }

            if (blocks > 50_000 || (characters += text?.Length ?? 0) > 8 << 20)
            {
                scan.Warn("Skipped an oversized Qoder transcript.");
                return null;
            }
            if (!string.IsNullOrWhiteSpace(text))
                messages.Add(new(role == "user" ? Role.User : Role.Assistant, text, at));
        }

        if (messages.Count == 0) return null;
        id ??= Path.GetFileNameWithoutExtension(file.Path);
        var history = index.History.GetValueOrDefault(id);
        var quest = index.Quests.GetValueOrDefault(id);
        var title = quest?.Title ?? history?.Title ?? Title(messages.FirstOrDefault(x => x.Role == Role.User)?.Text)
            ?? "Qoder " + ImportScan.Short(id, 8);
        return new(id, title, [.. messages], first, last ?? history?.Updated ?? file.Modified,
            quest?.TaskId is { } taskId && index.Archived.Contains(taskId), tools);
    }

    private static bool MatchId(JsonElement source, ref string? id)
    {
        if (source.ValueKind != JsonValueKind.Object) return true;
        foreach (var field in source.EnumerateObject())
        {
            if (field.Name is not ("sessionId" or "session_id") || field.Value.ValueKind == JsonValueKind.Null)
                continue;
            var value = StringValue(field.Value);
            if (!ValidId(value) || id != null && id != value) return false;
            id = value;
        }
        return true;
    }

    private static bool ValidId(string? value) => value is { Length: > 0 and <= 512 } && value.Trim() == value &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    private static bool Worker(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object) return false;
        foreach (var field in item.EnumerateObject())
        {
            switch (field.Name)
            {
                case "parentSessionId" or "parent_session_id" or "parentToolUseId" or "parent_tool_use_id"
                    or "isSidechain" or "is_sidechain" or "isSubagent" or "is_subagent":
                    if (Present(field.Value)) return true;
                    break;
                case "sessionType" or "session_type" or "mode":
                    if (StringValue(field.Value)?.Trim().ToLowerInvariant() is
                        "worker" or "subagent" or "sub_agent" or "sub-agent" or "agent_worker" or
                        "sidechain" or "expert" or "internal" or "child") return true;
                    break;
            }
        }
        return false;
    }

    private static bool Hidden(JsonElement item) =>
        Present(Field(item, "hidden")) || Present(Field(item, "isHidden")) ||
        Present(Field(item, "isMeta")) || Field(item, "visible").ValueKind == JsonValueKind.False;

    private static bool Present(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False => false,
        JsonValueKind.String => !value.ValueEquals(""),
        JsonValueKind.Number => !value.TryGetInt64(out long n) || n != 0,
        _ => true
    };

    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static string? StringValue(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    private static string? Text(JsonElement item, string key) => StringValue(Field(item, key));

    private static string? Title(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var title = new StringBuilder();
        bool space = false;
        foreach (char c in value)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                space = title.Length != 0;
                continue;
            }
            if (space) title.Append(' ');
            space = false;
            title.Append(c);
            if (title.Length >= 200) break;
        }
        if (title.Length == 0) return null;
        if (char.IsHighSurrogate(title[^1])) title.Length--;
        return ImportScan.Short(title.ToString(), 200).TrimEnd();
    }

    private static DateTimeOffset? Timestamp(JsonElement value)
    {
        var text = StringValue(value);
        if (text is { Length: > 128 }) return null;
        if (text != null && value.TryGetDateTimeOffset(out var timestamp)) return timestamp;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number))
        {
            if (!double.IsFinite(number)) return null;
            if (Math.Abs(number) >= 100_000_000_000) number /= 1000;
            try { return DateTimeOffset.UnixEpoch.AddSeconds(number); }
            catch (ArgumentOutOfRangeException) { }
        }
        return null;
    }
}
