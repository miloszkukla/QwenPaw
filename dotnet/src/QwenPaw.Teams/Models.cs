using System.Text.Json;
using QwenPaw.Inbox;

namespace QwenPaw.Teams;

public sealed record TeamAgent(string Id, string Name);

public sealed record AgentRequest(string ToAgent, string Text, string? SessionId = null, double? TimeoutSeconds = null,
    string? ClientRequestId = null, JsonElement? Metadata = null, bool NotifyUser = false);

public sealed record SubagentRequest(string Task, bool Fork = false, double? TimeoutSeconds = null,
    string[]? AllowedTools = null, string[]? Skills = null, string? ClientRequestId = null);

public sealed record TeamReply(TaskRecord Task, string? Text);

public sealed record TeamProgress(string TaskId, TaskState State, string? Status, string? Preview,
    int CompletedTools, DateTimeOffset StartedAt, DateTimeOffset Deadline);

public sealed record DispatchResult(int Index, TaskRecord? Task, string? Error);
