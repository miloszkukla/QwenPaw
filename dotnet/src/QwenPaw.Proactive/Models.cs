namespace QwenPaw.Proactive;

/// <summary>Plain text input for one tool-free model completion.</summary>
public sealed record ProactivePrompt(string AgentId, string ChatId, string SystemPrompt, string UserPrompt);

/// <summary>Use Id as the inbox idempotency key. A retried delivery carries identical content and identity.</summary>
public sealed record ProactiveSuggestion(string Id, string AgentId, string ChatId, string Text, DateTimeOffset CreatedAt);

public sealed record ProactiveStatus(string AgentId, string ChatId, bool Enabled, int IdleMinutes,
    DateTimeOffset? LastUserAt, DateTimeOffset? DueAt, DateTimeOffset? LastSentAt, bool Running);
