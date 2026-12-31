using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Data;
using QwenPaw.Documents;
using QwenPaw.Kanban;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    private Task? _dispatch;
    private readonly Lock _boardLock = new();
    public KanbanService Board { get; }

    public void SetBoardDispatch(bool enabled)
    {
        lock (_boardLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!enabled) { Board.DisableDispatch(); return; }
            Board.EnableDispatch();
            if (_dispatch is not { IsCompleted: false })
                _dispatch = Task.Run(() => Board.RunSchedulerAsync(cancellationToken: _stop.Token));
        }
    }

    public DocumentService Documents(string agentId) => new(Workspace(agentId));

    public bool DocumentToolsEnabled(string agentId) => Store.Setting("document-tools:" + agentId) == "1";

    public void EnableDocumentTools(string agentId, bool enabled) =>
        Store.SetSetting("document-tools:" + Agent(agentId).Id, enabled ? "1" : null);

    public DataWorkspace Data(string agentId) => new(Path.Combine(Root, "analysis"), Agent(agentId).Id);

    public IReadOnlyDictionary<string, string> SelectedData(string chatId) =>
        Store.Setting("data-chat:" + chatId) is { } selection
            ? JsonSerializer.Deserialize<Dictionary<string, string>>(selection) ?? []
            : new Dictionary<string, string>();

    public async Task SelectDataAsync(string chatId, IReadOnlyList<string> ids, CancellationToken token = default,
        IReadOnlyDictionary<string, string>? expectedRevisions = null)
    {
        var chat = Chat(chatId);
        if (chat.Channel != "console" || chat.Archived)
            throw new InvalidOperationException("Choose an active local chat.");
        if (ids.Count > 64) throw new ArgumentException("Choose up to 64 datasets.");
        var workspace = Data(chat.AgentId);
        Dictionary<string, string> revisions = new(StringComparer.Ordinal);
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            var item = await workspace.DescribeAsync(id, token).ConfigureAwait(false);
            if (expectedRevisions != null && expectedRevisions.GetValueOrDefault(id) != item.Revision)
                throw new InvalidOperationException("Dataset changed. Review the current snapshot before linking again.");
            revisions.Add(id, item.Revision);
        }
        token.ThrowIfCancellationRequested();
        Store.SetSetting("data-chat:" + chatId, revisions.Count == 0 ? null : JsonSerializer.Serialize(revisions));
    }

    private IReadOnlyList<ToolBinding> AnalysisTools(ChatSpec chat)
    {
        if (chat.Channel != "console" || Store.Setting("data-chat:" + chat.Id) is not { } grant) return [];
        var selected = JsonSerializer.Deserialize<Dictionary<string, string>>(grant);
        if (selected is not { Count: > 0 }) return [];
        try
        {
            var tools = DataTools.Create(Data(chat.AgentId), [.. selected.Keys], expectedRevisions: selected);
            return tools.Select(binding => new ToolBinding(binding.Definition, (call, ct) =>
            {
                if (Store.Setting("data-chat:" + chat.Id) != grant)
                    throw new InvalidOperationException("The selected datasets have changed.");
                return binding.Execute(call, ct);
            })).ToArray();
        }
        catch (DataAnalysisException ex) when (ex.Failure is DataFailure.Missing or DataFailure.Conflict)
        {
            // A deleted or replaced dataset must be selected afresh. Ordinary chat remains available.
            return [];
        }
    }
}
