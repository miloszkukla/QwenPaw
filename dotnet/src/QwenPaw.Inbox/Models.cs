using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Inbox;

public enum DecisionState { Pending, Approved, Denied, Dismissed, Expired }
public enum TaskState { Running, Completed, Failed, Cancelled, TimedOut }
public enum CancelPolicy { Abandon, RequestCancel, Terminate }

public sealed record Decision(string Id, DecisionState State = DecisionState.Pending, DateTimeOffset? ExpiresAt = null);

public sealed record InboxMessage(string AgentId, string SourceType, string? SourceId, string EventType,
    string Status, string Title, string Body, string Severity = "info", string? RunId = null, string? SessionId = null,
    JsonElement? Payload = null, Decision? Decision = null)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public bool Read { get; init; }
}

public sealed record InboxPage(IReadOnlyList<InboxMessage> Events, int Total, int UnreadCount);
public sealed record InboxDeletion(bool Deleted, string? RunId, bool TraceDeleted);
public sealed record Notification(string Id, string Category, string AgentId, string Title, string Body,
    DateTimeOffset CreatedAt, string? SessionId, string? InboxEventId);
public sealed record TraceEntry(DateTimeOffset At, ChatMessage Event);
public sealed record InboxTrace(string AgentId, string RunId, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt,
    string Status, IReadOnlyList<TraceEntry> Events, string? Error = null, JsonElement? Meta = null);

public sealed record TaskArtifact(string Name, long Size, DateTimeOffset CreatedAt);

public sealed record TaskRecord(string TaskId, string CallerAgentId, string CallerSessionId, string CallerUserId,
    string CallerChannel, string TargetAgentId, string TargetSessionId, string TargetChatId,
    string Title, string RootTaskId, DateTimeOffset CreatedAt, double TimeoutSeconds)
{
    public string? ClientRequestId { get; init; }
    public string? ParentTaskId { get; init; }
    public int Depth { get; init; }
    public TaskState State { get; init; }
    public string? RunId { get; init; }
    public bool NotifyUser { get; init; }
    public JsonElement? Metadata { get; init; }
    public JsonElement? Result { get; init; }
    public string? ResultSummary { get; init; }
    public string? Error { get; init; }
    public TaskArtifact[] Artifacts { get; init; } = [];
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset? CancelRequestedAt { get; init; }
    public DateTimeOffset? NotifiedAt { get; init; }
}

public sealed record TaskPage(IReadOnlyList<TaskRecord> Tasks, string? NextCursor);
public sealed record TaskWait(IReadOnlyList<TaskRecord> Tasks, bool TimedOut);
public sealed record CancelResult(TaskRecord Task, bool Cancelled, IReadOnlyList<TaskRecord> Descendants);
