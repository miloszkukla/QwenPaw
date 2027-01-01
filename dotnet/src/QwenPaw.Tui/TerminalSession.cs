using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Tui;

internal sealed record Draft(string Prompt, Attachment[] Files);

/// <summary>One UI owner. Background work publishes immutable snapshots through the shared runtime.</summary>
internal sealed partial class TerminalSession : IAsyncDisposable
{
    private readonly PawHost _host;
    private readonly ProjectAccess? _project;
    private readonly CancellationTokenSource _stop = new();
    private const int Page = 60;
    private LiveRun? _live;
    private bool _ownsLive;
    private Task<string?>? _command;
    private CancellationTokenSource? _commandStop;
    private string? _provider;
    private readonly List<Draft> _queue = [];
    private readonly List<Attachment> _files = [];

    internal TerminalSession(PawHost host, string? agentId = null, string? chatId = null, string? projectDirectory = null)
    {
        _host = host;
        Agent = agentId == null ? host.CurrentAgent : host.Agent(agentId);
        Theme = TerminalTheme.Resolve(host.Store.Setting("tui:theme") ?? "original");
        try
        {
            if (projectDirectory != null) _project = host.OpenProject(Agent.Id, projectDirectory);
            if (!string.IsNullOrWhiteSpace(chatId)) Resume(chatId);
            else Select(null);
        }
        catch
        {
            _project?.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    internal AgentProfile Agent { get; }
    internal string? ProjectDirectory => _project?.Directory;
    internal ChatSpec? Chat { get; private set; }
    internal ProviderProfile Model { get; private set; } = null!;
    internal TerminalTheme Theme { get; private set; }
    internal DraftEditor Editor { get; } = new();
    internal IReadOnlyList<Draft> Queue => _queue;
    internal IReadOnlyList<Attachment> Files => _files;
    internal IReadOnlyList<StoredMessage> History { get; private set; } = [];
    internal bool HasOlder { get; private set; }
    internal RunSnapshot? Snapshot { get; private set; }
    internal RunInfo? Last { get; private set; }
    internal ToolApproval? Approval { get; private set; }
    internal ToolApproval? Reviewed { get; set; }
    internal int ApprovalStart { get; set; }
    internal int ApprovalRows { get; set; }
    internal int ApprovalReadThrough { get; set; }
    internal int ApprovalPage { get; set; }
    internal bool Inspect { get; private set; }
    internal bool ToolsHidden { get; private set; }
    internal bool Busy => _live != null || _command != null;
    internal bool Quitting { get; private set; }
    internal bool Interrupting { get; private set; }
    internal string? Info { get; private set; }
    internal string? Alert { get; private set; }
    internal int Offset { get; set; }
    internal int PageRows { get; set; } = 8;
    internal int MaxOffset { get; set; }
    internal int EditWidth { get; set; } = 60;
    internal Picker? Menu { get; private set; }

    private bool CanResume(ChatSpec chat) => _project == null ||
        (chat.AgentId == Agent.Id && chat is { Channel: "console", Source: "chat", UserId: "local", Archived: false }
            && _host.ActiveAdvisor(chat) == null && _host.Runtime.Find(chat.Id) == null);

    private void Select(ChatSpec? chat)
    {
        if (chat != null && !CanResume(chat))
            throw new InvalidOperationException("Coding Mode needs an idle local chat with Advisor off.");
        var model = _host.Provider(chat?.ProviderId ?? Agent.ProviderId);
        Chat = chat;
        Model = model;
        _provider = chat?.ProviderId;
        Snapshot = null;
        _live = chat == null || _project != null ? null : _host.Runtime.Find(chat.Id);
        _ownsLive = false;
        Last = chat == null ? null : _host.Store.Runs(chat.Id).FirstOrDefault();
        Offset = 0;
        _files.Clear();
        RefreshHistory();
        if (_live != null) Tick();
    }

    private void Resume(string id)
    {
        var chats = _host.Store.Chats(Agent.Id);
        var exact = chats.FirstOrDefault(c => c.Id == id);
        var sessions = chats.Where(c => c.SessionId == id).Take(2).ToArray();
        var matches = sessions.Length != 0 ? sessions : chats.Where(c => c.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase)
            || c.SessionId.StartsWith(id, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        Select(exact ?? (matches.Length switch
        {
            0 => throw new KeyNotFoundException("No matching active chat for this agent. Try /resume list."),
            1 => matches[0],
            _ => throw new ArgumentException("Multiple matching chats. Use a longer ID or /resume list.")
        }));
    }

    private void RefreshHistory()
    {
        var page = Chat == null ? [] : _host.Store.Messages(Chat.Id, limit: Page + 1);
        var latest = page.TakeLast(Page).ToArray();
        // Keep the loaded prefix when more messages arrive while the user is reading older rows.
        if (Offset > 0 && latest.Length != 0 && History.Any(row => row.Seq == latest[0].Seq))
        {
            History = [.. History.TakeWhile(row => row.Seq < latest[0].Seq), .. latest];
            return;
        }
        HasOlder = page.Count > Page;
        History = latest;
    }

    private void Scroll(int delta)
    {
        if (delta > 0 && Offset + delta > MaxOffset && HasOlder && Chat != null)
        {
            var page = _host.Store.Messages(Chat.Id, before: History[0].Seq, limit: Page + 1);
            HasOlder = page.Count > Page;
            History = [.. page.TakeLast(Page), .. History];
        }
        Offset = Math.Max(0, Offset + delta);
    }

    private void Start(Draft draft, bool workflow = false)
    {
        if (_project != null && workflow) throw new InvalidOperationException("Workflows are unavailable in Coding Mode.");
        Chat ??= _host.CreateChat(Agent.Id, providerId: _provider);
        var files = draft.Files.Length == 0 ? null : draft.Files;
        _live = _project != null ? _host.StartProjectTurn(_project, Chat.Id, draft.Prompt, files) :
            workflow ? _host.StartTurn(Chat.Id, draft.Prompt, files) :
            _host.StartLiteral(Chat.Id, draft.Prompt, files);
        _ownsLive = true;
        Snapshot = null;
        Offset = 0;
        Chat = _host.Chat(Chat.Id);
    }

    internal bool Tick()
    {
        if (Quitting) return false;
        var changed = false;
        if (_command is { IsCompleted: true })
        {
            try { Info = _command.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { Info = "Command cancelled."; }
            catch (Exception ex) { Alert = ex.Message; }
            _command = null;
            _commandStop?.Dispose();
            _commandStop = null;
            Interrupting = false;
            changed = true;
        }
        if (_live != null)
        {
            var latest = _live.Snapshot;
            if (!_ownsLive && latest.Approval is { LocalOnly: true })
                latest = latest with { Approval = null, Status = "Approve in the original terminal" };
            if (latest != Snapshot)
            {
                if (Snapshot?.Messages != latest.Messages || latest.IsTerminal) RefreshHistory();
                Snapshot = latest;
                Last = latest.Info;
                SetApproval(latest.Approval);
                if (latest.IsTerminal)
                {
                    _live = null;
                    _ownsLive = false;
                    Interrupting = false;
                    if (Last.State == RunState.Failed) Alert = Last.Error ?? "The turn failed.";
                }
                changed = true;
            }
        }
        if (!Busy && _queue.Count != 0 && !_queuePaused)
        {
            try
            {
                Start(_queue[0]);
                _queue.RemoveAt(0);
            }
            catch (Exception ex)
            {
                _queuePaused = true;
                Alert = $"{ex.Message} Queue paused. Use ↑ to edit or /retry.";
            }
            changed = true;
        }
        return changed;
    }

    private bool _queuePaused;

    private void SetApproval(ToolApproval? next)
    {
        if (Approval == next) return;
        if (Approval is { LocalOnly: false })
            _host.Inbox.ResolveDecision(Approval.AgentId, Approval.Id, DecisionState.Expired);
        Approval = next;
        Reviewed = null;
        ApprovalStart = ApprovalReadThrough = 0;
        if (next is { LocalOnly: false }) _host.Inbox.RequestApproval(next, Chat!.SessionId);
    }

    private void Interrupt()
    {
        if (_live != null)
        {
            var info = _live.Snapshot.Info;
            Interrupting = _host.Runtime.Stop(info.ChatId, info.Id) || Interrupting;
        }
        else if (_commandStop != null)
        {
            Interrupting = true;
            _commandStop.Cancel();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Quitting = true;
        try { await StopAsync().ConfigureAwait(false); }
        finally
        {
            _project?.Dispose();
            _stop.Dispose();
        }
    }

    private async ValueTask StopAsync()
    {
        _stop.Cancel();
        if (_command != null)
        {
            try { await _command.ConfigureAwait(false); }
            catch (Exception) { /* asynchronous command completed while the terminal was closing */ }
            _commandStop?.Dispose();
        }
        if (_ownsLive && _live != null)
        {
            Interrupt();
            await _live.Completion.ConfigureAwait(false);
            SetApproval(null);
        }
    }
}
