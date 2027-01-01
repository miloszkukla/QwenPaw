using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage;

/// <summary>A review of the last local turn, bound to this profile, conversation, runs and transcript.</summary>
public sealed record RetrySnapshot(ChatSpec Chat, RunInfo Run, long RequestSeq, ChatMessage Request,
    int PrefixCount, string Revision);

/// <summary>Original, unsent input. Escape any leading slash before putting Text in a command-aware editor.</summary>
public sealed record RetryDraft(ChatSpec Chat, string Text, Attachment[]? Attachments);

public sealed partial class PawStore
{
    /// <summary>Review the newest request without changing either the chat or its Scroll state.</summary>
    public RetrySnapshot ReviewRetry(ChatSpec expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        return ReadMessageSnapshot((db, connection) => RetryRow(db, connection, expected, cancellationToken),
            cancellationToken).GetAwaiter().GetResult();
    }

    /// <summary>Create an independent prefix and editable draft. The host holds the original chat's idle lease.</summary>
    public RetryDraft BranchRetry(RetrySnapshot review, string? name = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(review);
        ArgumentNullException.ThrowIfNull(review.Chat);
        cancellationToken.ThrowIfCancellationRequested();
        return Write(db =>
        {
            var current = RetryRow(db, _connection, review.Chat, cancellationToken);
            if (review with { Request = current.Request } != current || !SameRequest(review.Request, current.Request))
                throw new SessionConflictException(SessionConflict.Changed);

            var parent = current.Chat;
            var child = ChatSpec.Create(parent.AgentId, RetryName(parent.Name, name)) with
            {
                ParentChatId = parent.Id,
                GroupId = parent.GroupId,
                ProviderId = parent.ProviderId,
                ReasoningPreferences = parent.ReasoningPreferences
            };
            // Only persisted parent preferences may seed a child. Insert once, with no inherited
            // run IDs, usage, Scroll pointers, permissions or pending automation.
            db.Execute("INSERT INTO chats(id, payload) VALUES ($1, $2)", child.Id, JsonSerializer.Serialize(child, Json));
            int copied = db.Execute("""
                INSERT INTO messages(chat_id, message_id, payload)
                SELECT $1, message_id, payload FROM messages
                WHERE chat_id = $2 AND seq < $3 ORDER BY seq
                """, child.Id, parent.Id, current.RequestSeq);
            if (copied != current.PrefixCount) throw new SessionConflictException(SessionConflict.Changed);
            cancellationToken.ThrowIfCancellationRequested();
            return new RetryDraft(child, current.Request.Text, current.Request.Attachments);
        });
    }

    private static bool SameRequest(ChatMessage? reviewed, ChatMessage saved)
    {
        static bool Same<T>(T[]? a, T[]? b) => a == null ? b == null : b != null && a.SequenceEqual(b);
        return reviewed != null && Same(reviewed.Attachments, saved.Attachments) && Same(reviewed.ToolCalls, saved.ToolCalls) &&
            reviewed with { Attachments = saved.Attachments, ToolCalls = saved.ToolCalls } == saved;
    }

    private static string RetryName(string original, string? name)
    {
        static bool Valid(string text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 200 &&
            !text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
        if (name == null)
        {
            string title = "Retry · " + original;
            return Valid(title) ? title : "Retry";
        }
        if (!Valid(name)) throw new ArgumentException("Enter a single-line name of at most 200 characters.", nameof(name));
        _ = new System.Text.UTF8Encoding(false, true).GetByteCount(name);
        return name.Trim();
    }

    private static RetrySnapshot RetryRow(Database db, SqliteConnection connection, ChatSpec expected,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var chat = CurrentChat(db, expected);
        if (expected.Archived || chat.ParentChatId != expected.ParentChatId ||
            chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false })
            throw new InvalidOperationException("Choose an active local owner conversation to retry.");
        RequireIdle(db, chat.Id);
        if (db.Scalar("SELECT payload FROM runs WHERE chat_id = $1 ORDER BY started DESC, rowid DESC LIMIT 1",
            chat.Id) is not string payload)
            throw new InvalidOperationException("No local run is available to retry.");
        var run = Decode<RunInfo>(payload);
        StoredMessage? request = null;
        int prefix = 0;
        var tools = new RetryTools();
        bool partial = false, answer = false;
        // Only a candidate request and split tool groups need their bodies. The revision and the
        // INSERT … SELECT both use the original payload, including every earlier attachment.
        foreach (var row in db.Query("""
            SELECT seq, run_id, CASE
                WHEN run_id = $2 AND json_extract(payload, '$.Role') = 'User' THEN payload
                WHEN json_extract(payload, '$.TranscriptGroup') IS NOT NULL THEN payload
                ELSE json_replace(payload, '$.Text', '', '$.Attachments', NULL, '$.Reasoning', NULL)
            END FROM messages WHERE chat_id = $1 ORDER BY seq
            """, Stored, chat.Id, run.Id))
        {
            token.ThrowIfCancellationRequested();
            var message = row.Message;
            if (partial) throw new InvalidOperationException("An unfinished response precedes another message.");
            if (request == null && row.RunId == run.Id)
            {
                if (!message.IsRequest || message.ContextTag != null || message.IsError || message.Reasoning != null ||
                    message.Attachments?.Any(file => file == null) == true ||
                    string.IsNullOrWhiteSpace(message.Text) && message.Attachments is not { Length: > 0 })
                    throw new InvalidOperationException("The newest run must start with an original user request.");
                request = row;
            }
            else if (request == null) prefix = checked(prefix + 1);
            else if (row.RunId != run.Id || message.IsRequest)
                throw new InvalidOperationException("The newest request does not own the final turn.");

            tools.Accept(row);
            answer = message.Role == Role.Assistant && message.ToolCalls is not { Length: > 0 };
            // Only a discarded answer at the very end of a stopped or failed turn can be unfinished.
            partial = message.IsPartial;
            if (partial && (request == null || !answer || run.State == RunState.Completed))
                throw new InvalidOperationException("An unfinished message prevents retry.");
        }
        if (tools.Pending) throw new InvalidOperationException("A tool call has no settled result.");
        if (request == null || run.State == RunState.Completed && !answer)
            throw new InvalidOperationException("The newest run has no complete request and response boundary.");

        var session = SessionRow(db, connection, chat.AgentId, chat.Id, token)
            ?? throw new SessionConflictException(SessionConflict.Missing);
        return new(chat, run, request.Seq, request.Message, prefix, session.Revision);
    }

    // IDs may repeat in later exchanges. Each group must close within its own run, with exactly
    // one result per call, before another message or the branch boundary.
    private sealed class RetryTools
    {
        private readonly Dictionary<string, string> _calls = new(StringComparer.Ordinal);
        private readonly List<ChatMessage> _split = [];
        private long _remaining = TranscriptToolGroup.MaxBytes;
        private string? _run;
        internal bool Pending => _calls.Count != 0 || _split.Count != 0;

        internal void Accept(StoredMessage row)
        {
            static InvalidOperationException Invalid() => new("An ambiguous tool exchange prevents retry.");
            var message = row.Message;
            if (message.TranscriptGroup is { } group)
            {
                _remaining -= TranscriptToolGroup.BodyBytes(message);
                if (_calls.Count != 0 || group.Calls is < 2 or > TranscriptToolGroup.MaxCalls ||
                    _remaining < 0 || group.Index != _split.Count || group.Index >= 2 * group.Calls ||
                    _split.Count > 0 && (row.RunId != _run || _split[0].TranscriptGroup?.Id != group.Id))
                    throw Invalid();
                _run = row.RunId;
                _split.Add(message);
                if (_split.Count == 2 * group.Calls)
                {
                    if (!TranscriptToolGroup.TryCombine(_split, out _)) throw Invalid();
                    _split.Clear();
                    _remaining = TranscriptToolGroup.MaxBytes;
                }
                return;
            }
            if (_split.Count > 0) throw Invalid();
            if (message.Role == Role.Tool)
            {
                if (row.RunId != _run || message.ToolCalls is { Length: > 0 } || message.ToolCallId == null ||
                    !_calls.Remove(message.ToolCallId, out string? name) || message.ToolName != null && message.ToolName != name)
                    throw Invalid();
                return;
            }
            if (Pending || message.ToolCallId != null || message.ToolName != null) throw Invalid();
            if (message.ToolCalls is not { Length: > 0 } calls) return;
            if (message.Role != Role.Assistant) throw Invalid();
            _run = row.RunId;
            foreach (var call in calls)
                if (call == null || string.IsNullOrWhiteSpace(call.Id) || string.IsNullOrWhiteSpace(call.Name) ||
                    !_calls.TryAdd(call.Id, call.Name)) throw Invalid();
        }
    }
}
