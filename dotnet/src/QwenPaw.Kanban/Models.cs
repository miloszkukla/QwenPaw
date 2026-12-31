using System.Text.Json.Serialization;
using QwenPaw.Inbox;
using QwenPaw.Runtime;

namespace QwenPaw.Kanban;

public enum KanbanColumn { Backlog, Todo, InProgress, Review, Done }

public sealed record KanbanAttempt(string AgentId, string ChatId, string SessionId, DateTimeOffset StartedAt,
    string? TaskId = null, string? RunId = null, TaskState State = TaskState.Running,
    DateTimeOffset? FinishedAt = null, string? Summary = null, string? Error = null);

public sealed record KanbanCard(string Id, string Title, string Description, string? Assignee, string Language,
    KanbanColumn Column, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, DateTimeOffset? DueAt = null)
{
    public long Revision { get; init; }
    public DateTimeOffset? QueuedAt { get; init; }
    public string? Error { get; init; }
    public KanbanAttempt[] Attempts { get; init; } = [];
    [JsonIgnore] public KanbanAttempt? LastAttempt => Attempts.LastOrDefault();
    [JsonIgnore] public string? TaskId => LastAttempt?.TaskId;
    [JsonIgnore] public string? RunId => LastAttempt?.RunId;
    [JsonIgnore] public string? ChatId => LastAttempt?.ChatId;
    [JsonIgnore] public string? Summary => LastAttempt?.Summary;
}

public sealed record AgentLane(string? AgentId, string Name, bool Available,
    KanbanCard? Running, IReadOnlyList<KanbanCard> Queue, IReadOnlyList<KanbanCard> Cards);

public sealed record KanbanProgress(KanbanCard Card, string? Status, string? Partial,
    ToolApproval? Approval, string? ToolName, long Revision = 0);
