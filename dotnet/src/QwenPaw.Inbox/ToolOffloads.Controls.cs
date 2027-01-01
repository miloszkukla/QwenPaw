namespace QwenPaw.Inbox;

public enum ToolCallAction { Keep, Move, Cancel }
public enum ToolCallStatus { Running, Kept, Moving, Cancelling }

/// <summary>Local invocation identity and availability at the time of the snapshot.</summary>
public sealed record ActiveToolCall(
    string Id, string RunId, string AgentId, string ChatId, string Name, ToolCallStatus Status,
    TimeSpan Elapsed, TimeSpan? MoveRemaining, bool CanMove, bool CanKeep, bool CanCancel);

public sealed partial class ToolOffloads
{
    private static bool Identifier(string value) => value is { Length: > 0 and <= 128 } &&
        char.IsAsciiLetterOrDigit(value[0]) && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.');

    /// <summary>Only this host's foreground invocations. Never includes provider IDs, input or output.</summary>
    public IReadOnlyList<ActiveToolCall> ActiveCalls(string agentId, string? chatId = null, int limit = 100) =>
        ActiveCalls(agentId, chatId, limit, out _);

    /// <summary>Count matching invocations and limit the returned rows in a single snapshot.</summary>
    public IReadOnlyList<ActiveToolCall> ActiveCalls(string agentId, string? chatId, int limit, out int total)
    {
        total = 0;
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (limit is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(limit));
        lock (_gate)
        {
            if (_shutdown != null || !Identifier(agentId)) return [];
            var calls = new List<ActiveToolCall>();
            var now = _clock.GetTimestamp();
            bool space = HasSpace(agentId);
            foreach (var item in _active.Values)
            {
                if (item.Chat.AgentId != agentId || chatId != null && item.Chat.Id != chatId ||
                    item.Finishing || item.Task != null || item.Work?.IsCompleted == true || item.Parent.IsCancellationRequested ||
                    !Identifier(item.RunId) || !Identifier(item.Chat.Id)) continue;
                total++;
                if (calls.Count == limit) continue;
                var elapsed = _clock.GetElapsedTime(item.Started, now);
                if (elapsed < TimeSpan.Zero) elapsed = TimeSpan.Zero;
                bool canKeep = item.Automatic && item.Status == ToolCallStatus.Running;
                bool available = item.Status is ToolCallStatus.Running or ToolCallStatus.Kept;
                var left = item.Timeout / 2 - elapsed;
                calls.Add(new(item.Id, item.RunId, agentId, item.Chat.Id, item.Name, item.Status, elapsed,
                    canKeep ? left > TimeSpan.Zero ? left : TimeSpan.Zero : null,
                    available && space && elapsed < item.Timeout, canKeep, available));
            }
            return calls;
        }
    }

    /// <summary>A decision applies to exactly one invocation. A successful cancel requests cooperation.</summary>
    public bool Control(string agentId, string runId, string id, ToolCallAction action, string? chatId = null)
    {
        if (!Identifier(agentId) || !Identifier(runId) || !Identifier(id)) return false;
        lock (_gate)
        {
            if (!_active.TryGetValue(id, out var item) || item.Chat.AgentId != agentId || item.RunId != runId ||
                !Identifier(item.Chat.Id) || chatId != null && item.Chat.Id != chatId) return false;
            return DecideLocked(item, action);
        }
    }

    // A reserved slot counts before the journal write, so concurrent moves cannot overbook an agent.
    private bool HasSpace(string agentId) =>
        _active.Values.Count(e => e.Status == ToolCallStatus.Moving && e.Chat.AgentId == agentId) < 8;

    private bool DecideLocked(Entry item, ToolCallAction action)
    {
        if (_shutdown != null || item.Finishing || item.Status is ToolCallStatus.Moving or ToolCallStatus.Cancelling ||
            item.Parent.IsCancellationRequested || item.Stop.IsCancellationRequested || item.Work?.IsCompleted == true)
            return false;
        switch (action)
        {
            case ToolCallAction.Keep when item.Automatic && item.Status == ToolCallStatus.Running:
                item.Status = ToolCallStatus.Kept;
                return item.Keep.TrySetResult();
            case ToolCallAction.Move when _clock.GetElapsedTime(item.Started) < item.Timeout && HasSpace(item.Chat.AgentId):
                item.Status = ToolCallStatus.Moving;
                return item.Move.TrySetResult();
            case ToolCallAction.Cancel:
                item.Status = ToolCallStatus.Cancelling;
                item.RequestStop();
                return true;
            default:
                return false;
        }
    }
}
