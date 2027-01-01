using System.Text.Json.Serialization;

namespace QwenPaw.Core;

public enum ProviderKind { OpenAI, Responses, Anthropic, Gemini, Ollama, Codex }

/// <summary>Credentials are resolved at request time. Only the variable name is persisted.</summary>
public sealed record ProviderProfile(
    string Id, string Name, ProviderKind Kind, string BaseUrl, string Model,
    string? KeyVariable = null, int MaxTokens = 4096, double? Temperature = null, int ContextSize = 32768,
    string? ReasoningEffort = null, string? ServiceTier = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? TopP = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TopK = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? FrequencyPenalty = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? PresencePenalty = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Seed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Stop = null)
{
    [JsonIgnore]
    public bool RegisteredGguf => BaseUrl?.StartsWith("local://gguf/", StringComparison.Ordinal) == true;
    [JsonIgnore]
    public bool ManagedLocal => Id == "qwenpaw-local" || RegisteredGguf;
    [JsonIgnore]
    public bool TextOnlyTransport => ManagedLocal;
}

public sealed record AgentProfile(
    string Id, string Name, string Instructions, string ProviderId,
    bool ToolsEnabled = true, bool ShellEnabled = false, int MaxSteps = 12,
    string[]? DisabledTools = null, string? FallbackProviderId = null);

public sealed partial record ChatSpec(
    string Id, string StorageId, string AgentId, string Name, string SessionId,
    string UserId, string Channel, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    bool Pinned = false, bool Archived = false, string Source = "chat",
    string? ParentChatId = null, string? GroupId = null, string? ProviderId = null)
{
    [JsonIgnore]
    public bool ImportedDialogue => Source is "import-codex" or "import-qoder";

    public static ChatSpec Create(string agentId, string name = "New chat", string? sessionId = null,
        string userId = "local", string channel = "console", string source = "chat")
    {
        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow;
        return new(id, id, agentId, name, sessionId ?? id, userId, channel, now, now, Source: source);
    }
}

public enum Role { System, User, Assistant, Tool }
public sealed record Attachment(string Name, string MediaType, string DataBase64);
public sealed record ToolCall(string Id, string Name, string Arguments, string? ThoughtSignature = null);
public sealed record ToolDefinition(string Name, string Description, string Schema, bool RequiresApproval = false);

public sealed record ChatMessage(
    Role Role, string Text, ToolCall[]? ToolCalls = null, string? ToolCallId = null,
    string? ToolName = null, Attachment[]? Attachments = null, bool IsError = false,
    bool IsPartial = false, string? Reasoning = null)
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ContextTag { get; init; }

    // Consecutive public messages from one parallel tool step in an imported transcript.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public TranscriptToolGroup? TranscriptGroup { get; init; }

    // Managed Flash may repeat its reasoning terminator in the content channel.
    // Keep the exact prefix separately so the owner can recover the original reply.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? LocalAnswerPrefix { get; init; }

    // Model-facing user messages can be continuation instructions within an active turn.
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRequest => IsUserRequest(Role, ContextTag);

    public static bool IsUserRequest(Role role, string? tag) => role == Role.User && tag is not
        ("auto_continue" or "loop_continuation" or "rubric_evaluation" or "task_notification" or "scroll_memory" or "visual_history" or "tool_media");
}

public sealed record HistoryRow(long Seq, ChatMessage Message)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int SourceCount { get; init; } = 1;
}
public readonly record struct HistoryPoint(long Seq, DateTimeOffset CreatedAt, bool IsRequest, bool IsPartial);
public sealed record TokenUsage(int InputTokens = 0, int OutputTokens = 0, int CachedTokens = 0);
public enum RunState { Running, WaitingForApproval, Completed, Cancelled, Failed, Interrupted }
public sealed partial record RunInfo(
    string Id, string ChatId, string ProviderId, string Model, RunState State,
    DateTimeOffset StartedAt, DateTimeOffset? EndedAt = null, TokenUsage? Usage = null, string? Error = null);
