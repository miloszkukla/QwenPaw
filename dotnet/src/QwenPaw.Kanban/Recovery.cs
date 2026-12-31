using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Scroll;

namespace QwenPaw.Kanban;

public sealed partial class KanbanService
{
    private TaskRecord? FindTask(KanbanCard card, KanbanAttempt attempt)
    {
        if (attempt.SessionId != SessionId(card.Id, attempt.ChatId)) return null;
        var task = attempt.TaskId is { } id
            ? _tasks.Inbox.GetTask(attempt.AgentId, id, attempt.SessionId)
            : _tasks.Inbox.Tasks(attempt.AgentId, attempt.SessionId).Tasks.SingleOrDefault(t => t.ClientRequestId == attempt.SessionId);
        return task != null && task.ClientRequestId == attempt.SessionId &&
            task.CallerAgentId == attempt.AgentId && task.TargetAgentId == attempt.AgentId &&
            task.CallerSessionId == attempt.SessionId && task.TargetSessionId == attempt.SessionId &&
            task.CallerChannel == Channel && task.CallerUserId == "local" && task.TargetChatId == attempt.ChatId &&
            (attempt.RunId == null || attempt.RunId == task.RunId)
            ? task : null;
    }

    private KanbanCard Reconcile(KanbanCard card)
    {
        var attempt = card.LastAttempt;
        if (attempt == null || attempt.AgentId != card.Assignee)
            throw new InvalidDataException("A running card needs an assigned attempt.");
        if (FindTask(card, attempt) is { } task)
            return Record(card, attempt with
            {
                TaskId = task.TaskId,
                RunId = task.RunId,
                State = task.State,
                FinishedAt = task.FinishedAt,
                Summary = task.ResultSummary,
                Error = task.Error
            });

        // Inbox retention can remove a terminal result before the next board visit.
        if (attempt.RunId is { } runId && OwnedChat(card, attempt) && _store.GetRun(runId) is { } info &&
            info.ChatId == attempt.ChatId)
        {
            if (info.State == RunState.Completed)
            {
                var last = _store.Messages(attempt.ChatId, runId, limit: 32).Select(r => r.Message)
                    .FirstOrDefault(m => m.Role == Role.Assistant && !m.IsPartial);
                var summary = last == null ? "Task completed." : EvictionIndex.VisibleText(last);
                return Record(card, attempt with
                {
                    State = TaskState.Completed,
                    Summary = summary.Length > 2000 ? summary[..2000] : summary,
                    FinishedAt = info.EndedAt
                });
            }
            if (info.State == RunState.Cancelled)
                return Record(card, attempt with { State = TaskState.Cancelled, FinishedAt = info.EndedAt });
        }
        return Record(card, attempt with
        {
            State = TaskState.Failed,
            FinishedAt = _clock.GetUtcNow(),
            Error = "Dispatch interrupted. Check previous work before retrying."
        });
    }

    private KanbanCard Record(KanbanCard card, KanbanAttempt attempt)
    {
        if (attempt.State == TaskState.Running && attempt == card.LastAttempt) return card;
        var updated = card with { Attempts = [.. card.Attempts[..^1], attempt] };
        return Changed(attempt.State switch
        {
            TaskState.Running => updated,
            TaskState.Completed => updated with { Column = KanbanColumn.Review },
            TaskState.Cancelled => ToBacklog(updated),
            _ => updated with
            {
                Column = KanbanColumn.Todo,
                QueuedAt = _clock.GetUtcNow(),
                Error = attempt.Error ?? "Task failed. Check previous work before retrying."
            }
        });
    }

    public async Task<KanbanCard> CancelAsync(string id, CancellationToken cancellationToken = default,
        long? expectedRevision = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var pending = Access(cards =>
        {
            var card = cards[Find(cards, id, expectedRevision)];
            if (card.Column != KanbanColumn.InProgress || card.LastAttempt is not { TaskId: { } taskId } attempt)
                return null;
            return _tasks.CancelAsync(attempt.AgentId, attempt.SessionId, taskId, CancelPolicy.Terminate, cancellationToken);
        });
        if (pending != null) await pending.ConfigureAwait(false);
        return Get(id);
    }
}
