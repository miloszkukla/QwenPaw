using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Teams;

/// <summary>Conversation-scoped calls and one-shot workers over the host's durable task journal.</summary>
public sealed partial class TeamService
{
    public const int MaxBatchSize = 10;
    public const int MaxConcurrentDispatches = 3;
    public const int MaxActiveTasks = 10;

    private const string AgentSource = "inter-agent";
    private const string WorkerSource = "subagent";
    private const string TeamChannel = "team";
    private readonly PawStore _store;
    private readonly PawRuntime _runtime;
    private readonly BackgroundTasks _tasks;
    private readonly Func<string, WorkspaceService>? _workspace;
    private InboxStore Inbox => _tasks.Inbox;

    public TeamService(PawStore store, PawRuntime runtime, BackgroundTasks tasks,
        Func<string, WorkspaceService>? workspace = null)
    {
        _store = store;
        _runtime = runtime;
        _tasks = tasks;
        _workspace = workspace;
    }

    private sealed record Work(string Target, string Source, string Text, string Prompt, double Timeout,
        string? Session = null, string? RequestId = null, JsonElement? Metadata = null, bool Notify = false,
        bool Fork = false, string[]? Allowed = null, bool IncludeContext = true);

    private static bool IsChild(ChatSpec chat) =>
        chat.Channel == TeamChannel || chat.Source is AgentSource or WorkerSource;

    private ChatSpec Caller(string id)
    {
        var chat = _store.GetChat(id) ?? throw new KeyNotFoundException("Caller chat not found.");
        if (IsChild(chat)) throw new UnauthorizedAccessException("Workers cannot create or manage other workers.");
        return chat;
    }

    // Session IDs alone may collide between different users, channels, or independently recreated chats.
    private static string Owner(ChatSpec caller) => Convert.ToHexStringLower(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            caller.Id,
            caller.AgentId,
            caller.StorageId,
            caller.SessionId,
            caller.UserId,
            caller.Channel,
            Created = caller.CreatedAt.UtcTicks
        })));

    public IReadOnlyList<TeamAgent> Agents(string callerChatId)
    {
        var caller = Caller(callerChatId);
        return _store.Agents().Where(a => a.Id != caller.AgentId).Select(a => new TeamAgent(a.Id, a.Name)).ToArray();
    }

    public TaskRecord Submit(string callerChatId, AgentRequest request) =>
        Send(Caller(callerChatId), request, 3600);

    public TaskRecord Spawn(string callerChatId, SubagentRequest request)
    {
        var caller = Caller(callerChatId);
        return Dispatch(caller, Prepare(caller, request, 3600));
    }

    public async Task<TeamReply> ChatAsync(string callerChatId, AgentRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var task = Send(Caller(callerChatId), request, 300);
        return await ForegroundAsync(callerChatId, task, cancellationToken).ConfigureAwait(false);
    }

    public async Task<TeamReply> RunSubagentAsync(string callerChatId, SubagentRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var caller = Caller(callerChatId);
        var task = Dispatch(caller, Prepare(caller, request, 600));
        return await ForegroundAsync(callerChatId, task, cancellationToken).ConfigureAwait(false);
    }

    private TaskRecord Send(ChatSpec caller, AgentRequest request, double timeout)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.ToAgent == caller.AgentId) throw new ArgumentException("Choose a different agent or spawn a worker.");
        if (!_store.Agents().Any(a => a.Id == request.ToAgent)) throw new ArgumentException("Unknown target agent.");
        var prefix = $"[Agent {caller.AgentId} requesting] ";
        var text = ValidateText(request.Text);
        var prompt = text.StartsWith(prefix, StringComparison.Ordinal) ? text : prefix + text;
        var work = new Work(request.ToAgent, AgentSource, text, prompt, request.TimeoutSeconds ?? timeout,
            request.SessionId, request.ClientRequestId, request.Metadata?.Clone(), request.NotifyUser);
        Validate(work);
        return Dispatch(caller, work);
    }

    private static string ValidateText(string text)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);
        if (text.Length > 100_000) throw new ArgumentException("A delegated prompt can contain up to 100,000 characters.");
        return text.Trim();
    }

    private static void Validate(Work work)
    {
        if (!double.IsFinite(work.Timeout) || work.Timeout is <= 0 or > 86_400)
            throw new ArgumentException("Choose a positive timeout of at most 24 hours.");
        if (work.RequestId != null && (string.IsNullOrWhiteSpace(work.RequestId) || work.RequestId.Length > 200 ||
            work.RequestId.Trim() != work.RequestId || work.RequestId.Any(char.IsControl)))
            throw new ArgumentException("Invalid client request ID.");
        if (work.Metadata is not { } metadata) return;
        if (metadata.ValueKind != JsonValueKind.Object || JsonSerializer.SerializeToUtf8Bytes(metadata).Length > 8192)
            throw new ArgumentException("Metadata must be a JSON object up to 8 KiB.");
        var keys = 0;
        void Inspect(JsonElement part, int depth)
        {
            if (part.ValueKind == JsonValueKind.Array)
                foreach (var item in part.EnumerateArray()) Inspect(item, depth);
            if (part.ValueKind != JsonValueKind.Object) return;
            if (depth > 2) throw new ArgumentException("Metadata is too deeply nested.");
            foreach (var item in part.EnumerateObject())
            {
                if (++keys > 50) throw new ArgumentException("Use at most 50 metadata fields.");
                Inspect(item.Value, depth + 1);
            }
        }
        Inspect(metadata, 1);
    }

    private static string Fingerprint(Work work) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(work)));

    private TaskRecord Dispatch(ChatSpec caller, Work work)
    {
        if (caller.Archived) throw new InvalidOperationException("Restore this archived chat before delegating.");
        var owner = Owner(caller);
        // Keep the capacity check, retry lookup and chat allocation together across CLI and desktop hosts.
        using var gate = new Mutex(false, "QwenPaw.Teams." + owner, ProfileSynchronization.Scope);
        try
        {
            if (!gate.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException("This chat is busy submitting work.");
        }
        catch (AbandonedMutexException) { }
        try
        {
            var current = Caller(caller.Id);
            if (current.Archived || Owner(current) != owner)
                throw new InvalidOperationException("The caller changed while submitting the task.");
            var fingerprint = work.RequestId == null ? null : Fingerprint(work);
            if (work.RequestId != null)
            {
                var prior = Records(caller).FirstOrDefault(t => t.ClientRequestId == work.RequestId);
                if (prior != null)
                {
                    if (!Owned(caller, prior) || prior.Metadata is not { } meta ||
                        !meta.TryGetProperty("request_fingerprint", out var previous) || previous.GetString() != fingerprint)
                        throw new InvalidOperationException("Client request ID already in use for different work.");
                    return prior;
                }
            }
            if (Records(caller, TaskState.Running).Count(t => Owned(caller, t)) >= MaxActiveTasks)
                throw new InvalidOperationException("This chat has ten active tasks. Wait for one to finish.");
            var target = Target(caller, owner, work);
            var stamp = JsonSerializer.SerializeToElement(new
            {
                team_owner = owner,
                team_kind = work.Source,
                fork = work.Fork,
                request_fingerprint = fingerprint,
                metadata = work.Metadata
            });
            var task = _tasks.Submit(caller.Id, target.Id, work.Prompt, title: work.Text,
                clientRequestId: work.RequestId, timeoutSeconds: work.Timeout, notifyUser: work.Notify,
                metadata: stamp, interactive: false, allowedTools: work.Allowed, includeWorkspaceContext: work.IncludeContext);
            return Owned(caller, task) ? task : throw Missing();
        }
        finally { gate.ReleaseMutex(); }
    }

    private ChatSpec Target(ChatSpec caller, string owner, Work work)
    {
        if (work.Session != null)
        {
            var existing = _store.FindChat(work.Target, work.Session, owner, TeamChannel);
            if (existing == null || existing.Archived || existing.Source != AgentSource)
                throw new KeyNotFoundException("No matching active session for this caller and target.");
            return existing;
        }
        var same = work.Source == WorkerSource;
        var session = same ? $"subagent-{Guid.NewGuid():N}" : $"{caller.AgentId}:to:{work.Target}:{Guid.NewGuid():N}";
        var target = ChatSpec.Create(work.Target, TextBounds.Clip(work.Text, 72), session, owner, TeamChannel, work.Source)
            with
        {
            ProviderId = same ? caller.ProviderId : null,
            ParentChatId = work.Fork ? caller.Id : null,
            GroupId = same ? "subagents" : "team"
        };
        _store.SaveChat(target);
        if (work.Fork) CopySettledConversation(caller, target);
        return target;
    }

    private void CopySettledConversation(ChatSpec caller, ChatSpec child)
    {
        // A live tool invocation must not become an unanswered call in the child conversation.
        var completed = _store.Runs(caller.Id).Where(r => r.State == RunState.Completed)
            .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        var rows = _store.Messages(caller.Id, limit: 200).Where(r => r.RunId == null || completed.Contains(r.RunId))
            .Select(r => r.Message).Where(m => !m.IsPartial && m.Role is Role.Assistant or Role.User);
        foreach (var message in rows)
        {
            var text = EvictionIndex.VisibleText(message);
            if (!string.IsNullOrWhiteSpace(text))
                _store.Append(child.Id, new ChatMessage(message.Role, text));
        }
    }
}
