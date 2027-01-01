using System.Buffers.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage;

public sealed partial class PawStore
{
    private static int ImportTranscript(Database db, ChatSpec chat, string path, ImportOmissions omitted,
        LegacyScrollRestore? restore)
    {
        using var snapshot = new SourceDatabase(path);
        var source = snapshot.Db;
        if (source.Scalar("PRAGMA application_id") is not 0x51504345L || source.Scalar("PRAGMA user_version") is not 1L)
            throw new InvalidDataException("Unsupported upstream transcript format.");
        var owners = source.Query("""
            SELECT session_id, coalesce(nullif(user_id, ''), session_id), channel, storage_id FROM transcript_sessions
            """, row => (Key: (row.GetString(0), row.GetString(1), row.GetString(2)), Storage: row.GetString(3))).ToArray();
        if (owners.Length == 0 && source.Scalar("SELECT 1 FROM transcript_messages LIMIT 1") is null)
            return 0;
        if (owners.Length != 1 || owners[0].Key != Identity(chat) || owners[0].Storage != chat.StorageId)
            throw new InvalidDataException("The selected registry and transcript owners do not match.");

        var ranges = TranscriptRanges(source, chat.SessionId);
        var checkpoint = restore == null ? null : TranscriptScroll.Read(source, chat, ranges);
        var runs = new Dictionary<string, string>(StringComparer.Ordinal);
        var completed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var turn in source.Query("""
            SELECT t.turn_id, t.status, t.created_at, t.finished_at, u.usage_json
            FROM transcript_turns t LEFT JOIN projection_turn_usage u USING(session_id, turn_id)
            WHERE t.session_id = $1 ORDER BY t.turn_seq
            """, row => new
        {
            Id = row.GetString(0),
            State = row.GetString(1),
            Started = row.GetString(2),
            Finished = row.IsDBNull(3) ? null : row.GetString(3),
            Usage = row.IsDBNull(4) ? null : row.GetString(4)
        }, chat.SessionId))
        {
            if (ranges[turn.Id].Hidden) continue;
            if (turn.State != "completed") checkpoint?.Reject();
            else completed.Add(turn.Id);
            var id = Guid.NewGuid().ToString("N");
            runs.Add(turn.Id, id);
            var state = turn.State switch
            {
                "completed" => RunState.Completed,
                "cancelled" => RunState.Cancelled,
                "failed" => RunState.Failed,
                // The native host cannot resume execution in an upstream process.
                "running" => RunState.Interrupted,
                _ => throw new InvalidDataException("Unknown upstream turn status.")
            };
            using var snapshotUsage = turn.Usage is null ? null : JsonDocument.Parse(turn.Usage);
            JsonElement usage = default;
            snapshotUsage?.RootElement.TryGetProperty("usage", out usage);
            var run = new RunInfo(id, chat.Id, Field(usage, "provider_id") ?? "upstream",
                Field(usage, "model_name") ?? "unknown", state, Timestamp(turn.Started, chat.CreatedAt),
                turn.Finished is null ? null : Timestamp(turn.Finished, chat.UpdatedAt),
                usage.ValueKind == JsonValueKind.Object
                    ? new TokenUsage(Tokens(usage, "prompt_tokens"), Tokens(usage, "completion_tokens"),
                        Tokens(usage, "cache_read_tokens")) : null);
            Save(db, "runs", id, run);
        }

        var count = 0;
        var groups = new TranscriptBatches(Append);
        void Append(TranscriptPart part)
        {
            long inserted = ImportMessage(db, chat.Id, part.Message, runs[part.Turn]);
            checkpoint?.Add(part.Turn, part.Ordinal, part.Role, part.Payload, new(inserted, part.Message));
            count++;
        }
        foreach (var message in source.Query("""
            SELECT m.message_id, m.role, m.created_at, m.turn_id, m.ordinal, m.superseded_at, m.payload_json
            FROM transcript_message_payloads m JOIN transcript_turns t USING (session_id, turn_id)
            WHERE m.session_id = $1
            ORDER BY t.turn_seq, m.ordinal
            """, row =>
        {
            var turn = row.GetString(3);
            var range = ranges[turn];
            if (range.Cleared)
            {
                omitted.Cleared++;
                return null;
            }
            if (!row.IsDBNull(5) || row.GetInt64(4) >= range.ReplacedFrom)
            {
                omitted.Replaced++;
                return null;
            }
            return new
            {
                Id = row.GetString(0),
                Role = row.GetString(1),
                Ordinal = row.GetInt64(4),
                Created = row.GetString(2),
                Turn = turn,
                Payload = row.GetString(6)
            };
        }, chat.SessionId))
        {
            if (message == null)
            {
                groups.Flush();
                checkpoint?.Reject();
                continue;
            }
            using var envelope = JsonDocument.Parse(message.Payload);
            var payload = envelope.RootElement;
            if (message.Role == "system" || Field(payload, "type") == "progress")
            {
                groups.Flush();
                checkpoint?.Reject();
                continue;
            }
            var value = ConvertEnvelope(payload, message.Role) with
            {
                Id = message.Id,
                CreatedAt = Timestamp(message.Created, chat.CreatedAt)
            };
            groups.Add(new(message.Turn, message.Ordinal, message.Role, message.Payload, value),
                payload, completed.Contains(message.Turn));
        }
        groups.Flush();
        if (checkpoint != null)
        {
            string? state = restore!(chat, chat.SessionId, checkpoint.Agent, checkpoint.Verify(source, chat));
            if (state != null && !ReplaceSetting(db, "scroll:" + chat.Id, null, state))
                throw new InvalidDataException("A Scroll checkpoint already exists for the imported conversation.");
        }
        return count;
    }

    private static int Tokens(JsonElement item, string key) =>
        item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetInt32(out var count) && count >= 0 ? count : 0;

    private static ChatMessage ConvertEnvelope(JsonElement envelope, string role)
    {
        var type = Field(envelope, "type");
        var status = Field(envelope, "status");
        var author = role switch
        {
            "user" => Role.User,
            "assistant" => Role.Assistant,
            "tool" => Role.Tool,
            _ => throw new InvalidDataException("Unknown upstream message role.")
        };
        if (type is "plugin_call_output" or "function_call_output" or "mcp_tool_call_output")
        {
            if (TryTranscriptToolOutput(envelope, role, out var result, out _, out _)) return result;
            if (author == Role.Assistant)
                return new ChatMessage(author, envelope.GetRawText(), IsError: status == "failed",
                    IsPartial: status is "in_progress" or "created" or "cancelled");
        }
        var text = new List<string>();
        var calls = new List<ToolCall>();
        var attachments = new List<Attachment>();
        string? toolId = null, toolName = null;
        foreach (var block in envelope.GetProperty("content").EnumerateArray())
        {
            switch (Field(block, "type"))
            {
                case "text":
                    text.Add(Field(block, "text") ?? "");
                    break;
                case "refusal":
                    text.Add(Field(block, "refusal") ?? "");
                    break;
                case "data" when block.TryGetProperty("data", out var data):
                    if (type is "plugin_call" or "function_call" or "mcp_tool_call")
                    {
                        if (Field(data, "call_id") is { } id && Field(data, "name") is { } name)
                            calls.Add(new ToolCall(id, name, JsonOrText(data, "arguments") ?? "{}"));
                        else
                            text.Add(data.GetRawText());
                    }
                    else if (type is "plugin_call_output" or "function_call_output" or "mcp_tool_call_output")
                    {
                        toolId ??= Field(data, "call_id");
                        toolName ??= Field(data, "name");
                        text.Add(JsonOrText(data, "output") ?? "");
                    }
                    else
                        text.Add(data.ToString());
                    break;
                case "image":
                case "file":
                case "video":
                case "audio":
                    ReadMedia(block, text, attachments);
                    break;
                default:
                    text.Add(block.GetRawText());
                    break;
            }
        }

        var body = string.Join("\n", text);
        return new ChatMessage(author, type == "reasoning" ? "" : body,
            calls.Count == 0 ? null : calls.ToArray(), toolId, toolName,
            attachments.Count == 0 ? null : attachments.ToArray(), status == "failed",
            status is "in_progress" or "created" or "cancelled", type == "reasoning" ? body : null);
    }

    private static string? JsonOrText(JsonElement item, string key)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out var value) ||
            value.ValueKind == JsonValueKind.Null)
            return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
    }

    private static void ReadMedia(JsonElement block, List<string> text, List<Attachment> attachments)
    {
        var kind = Required(block, "type");
        var name = Field(block, "filename") ?? kind;
        var uri = Field(block, kind + "_url");
        if (kind == "audio" && Field(block, "data") is { Length: > 0 } audio && Base64.IsValid(audio))
        {
            attachments.Add(new Attachment(name, "audio/" + (Field(block, "format") ?? "wav"), audio));
            return;
        }
        if (uri is not null && uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var marker = uri.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (marker > 5 && Base64.IsValid(uri.AsSpan(marker + 8)))
            {
                attachments.Add(new Attachment(name, uri[5..marker], uri[(marker + 8)..]));
                return;
            }
        }
        // External files and URLs remain inert references, never network or filesystem reads.
        text.Add(uri is null ? $"[{name}]" : $"[{name}: {uri}]");
    }
}
