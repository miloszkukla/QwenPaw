namespace QwenPaw.Core;

public delegate Task<IReadOnlyList<ChatMessage>> ContextRefresh(bool recoverOverflow, CancellationToken cancellationToken);

public sealed record TurnRequest(
    ProviderProfile Provider, IReadOnlyList<ChatMessage> History,
    IReadOnlyList<ToolDefinition> Tools, int MaxSteps = 12, ProviderProfile? Fallback = null,
    ContextRefresh? RefreshContext = null, string? AgentId = null);

public enum TurnEventKind { Text, Reasoning, Message, Usage, Status }

/// <summary>Text and reasoning are deltas. Message is the complete message to persist.
/// Usage is incremental per provider call, including intermediate tool rounds.</summary>
public sealed record TurnEvent(TurnEventKind Kind, string? Text = null, ChatMessage? Message = null,
    TokenUsage? Usage = null, ProviderProfile? ActiveProvider = null);

public delegate Task<ChatMessage> ExecuteTool(ToolCall call, CancellationToken cancellationToken);

public interface IAgentLoop
{
    IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider,
        CancellationToken cancellationToken = default);
}

public sealed record ToolReview(bool Blocked = false, string? Message = null);

public interface IWorkspace
{
    string Root { get; }
    IReadOnlyList<ToolDefinition> Tools { get; }
    ToolReview Review(ToolCall call) => new();
    Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken cancellationToken = default);
    Task<ChatMessage> ExecuteForScrollAsync(ToolCall call, CancellationToken cancellationToken = default) =>
        ExecuteAsync(call, cancellationToken);
    Task<string> BuildContextAsync(string query, CancellationToken cancellationToken = default);
}

public interface IPawStore : IDisposable
{
    IReadOnlyList<AgentProfile> Agents();
    AgentProfile? GetAgent(string id) => Agents().FirstOrDefault(agent => agent.Id == id);
    void SaveAgent(AgentProfile agent);
    void DeleteAgent(string id);
    IReadOnlyList<ProviderProfile> Providers();
    void SaveProvider(ProviderProfile provider);
    void DeleteProvider(string id);
    IReadOnlyList<ChatSpec> Chats(string agentId, bool includeArchived = false);
    ChatSpec? GetChat(string id);
    void SaveChat(ChatSpec chat);
    ChatSpec SetChatProvider(ChatSpec expected, ProviderProfile? provider);
    ChatSpec SetChatReasoning(ChatSpec expected, ProviderProfile provider, string? effort) =>
        throw new NotSupportedException("This store does not support conversation reasoning preferences.");
    void DeleteChat(string id);
    ChatSpec Fork(string chatId, string throughMessageId, string name);
    IReadOnlyList<ChatMessage> History(string chatId);
    IReadOnlyList<HistoryRow> Rows(string chatId, long fromSeq = 1, long toSeq = long.MaxValue);
    IEnumerable<HistoryRow> Scan(string chatId, long fromSeq = 1, long toSeq = long.MaxValue, bool newestFirst = false)
    {
        var rows = Rows(chatId, fromSeq, toSeq);
        return newestFirst ? rows.Reverse() : rows;
    }
    IEnumerable<HistoryPoint> Timeline(string chatId) =>
        Scan(chatId, newestFirst: true).Select(row => new HistoryPoint(row.Seq, row.Message.CreatedAt,
            row.Message.IsRequest, row.Message.IsPartial));
    void Append(string chatId, ChatMessage message, string? runId = null);
    void SaveRun(RunInfo run);
    IReadOnlyList<RunInfo> Runs(string? chatId = null);
    string? Setting(string key);
    void SetSetting(string key, string? value);
}
