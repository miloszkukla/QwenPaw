using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPaw.Core;
using QwenPaw.Harness;
using QwenPaw.Host;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.ViewModels;

public interface IWindowActions
{
    Task<bool> ConfirmAsync(string title, string message, string confirm);
    Task<bool> ReviewDesktopAsync(string title, string details, CancellationToken token);
    Task<string?> AskAsync(string title, string label, string value = "", bool multiline = false);
    Task CopyAsync(string text);
    Task<IReadOnlyList<Attachment>> PickFilesAsync();
    Task<string[]?> ChooseToolsAsync(IReadOnlyList<ToolDefinition> choices, string[] selected, CancellationToken token);
    Task<Attachment?> CaptureScreenAsync(string model, Func<bool> current, CancellationToken token);
    Task<string?> DictateAsync(VoiceProfile profile, Func<bool> current, CancellationToken token);
    Task<string?> ChooseReasoningAsync(ProviderProfile profile, string? effort, CancellationToken token);
    Task<string?> PickAudioAsync();
    Task<bool> SaveAsync(string name, string text);
    Task ShowReceivedAsync(IReadOnlyList<ReceivedFile> files, Func<ReceivedFile, Task<byte[]>> read,
        Action<ReceivedFile> remove, CancellationToken token);
}

public sealed partial class SidebarChat(ChatSpec spec, ShellModel shell) : ObservableObject
{
    public ChatSpec Spec { get; } = spec;
    public string Name => Spec.Name;
    public bool Pinned => Spec.Pinned;
    public bool Running => shell.Host.Runtime.Find(Spec.Id) != null;
    public bool Archived => Spec.Archived;
    public bool Active => shell.InChat && shell.Chat?.Id == Spec.Id;
    public ShellModel Shell => shell;
}

public sealed partial class ShellModel : ObservableObject, IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, (string Draft, Attachment[] Files, bool SkillOnly, string[]? Tools)> _drafts = [];
    private readonly Dictionary<string, string> _observing = [];
    private CancellationTokenSource? _search;
    private LiveRun? _run;
    private bool _ready;

    public PawHost Host { get; }
    public IWindowActions Actions { get; }
    public ContextModel Context { get; }
    public CancellationToken Lifetime => _lifetime.Token;
    internal Func<CancellationToken, Task<CodexLoginStatus>> CheckCodexLogin { get; set; }
    public event Action? FocusRequested;
    public event Action<bool>? ScrollRequested;

    [ObservableProperty] public partial string Page { get; private set; } = "Chat";
    [ObservableProperty] public partial bool SidebarOpen { get; set; } = true;
    [ObservableProperty] public partial bool Compact { get; set; }
    [ObservableProperty] public partial bool InspectorOpen { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial bool ShowArchived { get; set; }
    [ObservableProperty] public partial string? Notice { get; private set; }
    [ObservableProperty] public partial bool Error { get; private set; }
    [ObservableProperty] public partial bool HasPrevious { get; private set; }
    [ObservableProperty] public partial AgentProfile Agent { get; private set; }
    [ObservableProperty] public partial ProviderProfile Provider { get; private set; }
    [ObservableProperty] public partial ChatSpec? Chat { get; private set; }
    [ObservableProperty] public partial string Draft { get; set; } = "";
    [ObservableProperty] public partial bool Busy { get; private set; }
    [ObservableProperty] public partial bool PlainChat { get; private set; }
    [ObservableProperty] public partial bool InteractiveAnswers { get; private set; }
    public bool CanRenderAnswers => InteractiveAnswers && LocalConversation;
    partial void OnInteractiveAnswersChanged(bool value) => OnPropertyChanged(nameof(CanRenderAnswers));
    [ObservableProperty] public partial bool ScrollOnly { get; private set; }
    [ObservableProperty] public partial bool SkillOnly { get; set; }
    [ObservableProperty] public partial string? Status { get; private set; }
    [ObservableProperty] public partial ToolApproval? Approval { get; private set; }
    [ObservableProperty] public partial ForegroundTool? PendingTool { get; private set; }
    [ObservableProperty] public partial IReadOnlyList<SidebarChat> Recent { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<AgentProfile> Agents { get; private set; } = [];
    [ObservableProperty] public partial IReadOnlyList<ProviderProfile> Providers { get; private set; } = [];
    public ObservableCollection<MessageModel> Messages { get; } = [];
    public ObservableCollection<Attachment> Attachments { get; } = [];
    public bool HasFiles => Attachments.Count > 0;
    public string ToolLabel => Loc.Get(ImportedDialogue ? (PlainChat ? "Shell.ChatOnly" : "Shell.ImportedChat") :
        SkillOnly ? "Chat.SkillOnly" : _nextProject != null || _run?.IsProject == true ? "Coding.Files" : HasToolSelection ? "Shell.EditTools" :
        PlainChat ? "Shell.ChatOnly" : ScrollOnly ? "Shell.ScrollOnly" : Agent.ToolsEnabled ? "Shell.ToolsOn" : "Shell.ContextOnly");
    public string ToolHint => ImportedDialogue ? Loc.Get("Shell.ImportedHint") :
        SkillOnly ? Loc.Get("Shell.SkillHint") :
        _run?.IsProject == true ? Loc.Get("Coding.Review") :
        HasToolSelection ? SelectionLabel :
        Loc.Get(ScrollOnly ? "Shell.RestoreTools" : PlainChat ? "Shell.UseScroll" : "Shell.UseChat");
    partial void OnPlainChatChanged(bool value) => Changed(nameof(ToolLabel), nameof(ToolHint));
    partial void OnScrollOnlyChanged(bool value) => Changed(nameof(ToolLabel), nameof(ToolHint));
    partial void OnSkillOnlyChanged(bool value)
    {
        if (value) StopChrome();
        Changed(nameof(ToolLabel), nameof(ToolHint));
    }
    [RelayCommand]
    private void ToggleTools()
    {
        if (_nextProject != null)
        {
            Navigate("Coding");
            return;
        }
        if (HasToolSelection)
        {
            ChooseToolsCommand.Execute(null);
            return;
        }
        if (ImportedDialogue)
        {
            PlainChat = !PlainChat;
            ScrollOnly = false;
            return;
        }
        if (SkillOnly)
        {
            Report(Loc.Get("Shell.SkillHint"), false);
            return;
        }
        if (HasAdvisor)
        {
            Report(Loc.Get("Chat.DisableAdvisorToChangeTools"));
            return;
        }
        StopChrome();
        var recall = PlainChat && Agent.ToolsEnabled && ScrollOptions.Load(Host.Store, Agent.Id).Enabled &&
            Agent.DisabledTools?.Contains(RecallHistory.Definition.Name) != true;
        PlainChat = !PlainChat && !ScrollOnly;
        ScrollOnly = recall;
        Changed(nameof(ShowSkillOnly), nameof(HasChatExtras));
    }
    public bool CanSend => !Busy && HasComposer && (HasFiles || !string.IsNullOrWhiteSpace(Draft));
    public bool ShowSetup => Provider.ManagedLocal && !Host.Models.IsReadyFor(Provider);
    public bool HasNotice => !string.IsNullOrEmpty(Notice);
    public bool HasApproval => Approval != null;
    public string? ApprovalTool => Approval?.Call.Name;
    public string? ApprovalWarning => Approval?.Warning;
    public string? ApprovalArguments => Approval is { LocalOnly: false } request ? request.Call.Arguments : null;
    public string? MoveTime => PendingTool?.MoveAt is { } time ? Loc.Format("Shell.MoveTime", time.LocalDateTime) : null;
    public bool HasStatus => Busy && !HasApproval && !string.IsNullOrWhiteSpace(Status);
    public bool HasHistory => Recent.Count > 0;
    public string HistoryHeading => Loc.Get(ShowArchived ? "Shell.Archived" : "Shell.Recent");
    public string EmptyHistory => Loc.Get(Search.Length > 0 ? "Shell.NoMatches" : ShowArchived ? "Shell.EmptyArchive" : "Shell.EmptyHistory");
    public bool InChat => Page == "Chat";
    public bool Welcome => Messages.Count == 0 && !BrowsingHistory && !Busy && HasComposer;
    public bool MobileChat => Chat?.Source == "mobile";
    public bool HasComposer => !Archived && !MobileChat;
    public bool ImportedDialogue => Chat?.ImportedDialogue == true;
    public bool HasChat => Chat != null;
    public bool LocalConversation => Chat is { Channel: "console", Source: "chat", UserId: "local" };
    public bool HasReceived => LocalConversation && Host.Store.Setting("delivery:" + Chat!.Id) != null;
    public bool VoiceReady => Host.Store.Setting("voice:" + Agent.Id) != null;
    public bool CanDictate => VoiceReady && HasComposer && (Chat == null || LocalConversation);
    public bool Archived => Chat?.Archived == true;
    public string Header => InChat ? Chat?.Name ?? Loc.Get("Navigation.NewChat") : Loc.PageTitle(Page);
    public bool HasProviderOverride => Chat?.ProviderId != null;
    public string ModelPickerHeading => Loc.Get(HasChat ? "Chat.ModelForChat" : "Chat.AgentDefaultModel");
    public string ModelLabel => Provider.Id == ModelRouter.Local.Id ? "QwenPaw-Flash 2B" :
        Provider.Kind == ProviderKind.Codex ? "Codex · " + Provider.Model : Provider.Model;
    public string Greeting => Loc.Format("Shell.Greeting", Agent.Name);
    public string ContextLabel => Chat == null || Context.Estimate == null ?
        Loc.Get("Shell.Context") : Loc.Format("Shell.ContextPercent", Context.Percent);
    internal void ContextChanged() => OnPropertyChanged(nameof(ContextLabel));
    public string PinLabel => Loc.Get(Chat?.Pinned == true ? "Shell.Unpin" : "Shell.Pin");
    public string ArchiveLabel => Loc.Get(Archived ? "Shell.Restore" : "Shell.Archive");

    public ShellModel(PawHost host, IWindowActions actions)
    {
        Host = host;
        CheckCodexLogin = host.Models.CheckCodexLoginAsync;
        Actions = actions;
        Agents = host.Store.Agents();
        Providers = host.Store.Providers();
        Agent = host.CurrentAgent;
        Provider = host.Provider(Agent.ProviderId);
        Context = new(this);
        Attachments.CollectionChanged += (_, _) => Changed(nameof(HasFiles), nameof(HasChatExtras), nameof(CanSend), nameof(ShowQueue), nameof(ComposerHint));
        Messages.CollectionChanged += (_, _) => Changed(nameof(Welcome), nameof(CanRetryLast));
        if (host.Store.Setting("last-chat:" + Agent.Id) is { } id && host.Store.GetChat(id) is { Archived: false } last
            && last.AgentId == Agent.Id) SelectChat(last);
        else Refresh();
        _ready = true;
    }

    private void Changed(params string[] properties)
    {
        foreach (var name in properties) OnPropertyChanged(name);
    }

    partial void OnSearchChanged(string value)
    {
        _search?.Cancel();
        _search?.Dispose();
        _search = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        _ = SearchAsync(value, _search.Token);
    }

    private async Task SearchAsync(string query, CancellationToken token)
    {
        try
        {
            if (query.Length > 0) await Task.Delay(150, token);
            var (owner, archive) = (Agent.Id, ShowArchived);
            var chats = await Task.Run(() => FindChats(owner, query, archive), token);
            if (!token.IsCancellationRequested && Agent.Id == owner && ShowArchived == archive) Recent = chats;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Report(ex.Message); }
    }

    private SidebarChat[] FindChats(string owner, string query, bool archived)
    {
        var items = string.IsNullOrWhiteSpace(query)
            ? Host.Store.Chats(owner, archived) : Host.Store.Search(owner, query.Trim(), archived, limit: 500);
        return items.Where(c => c.Archived == archived).Select(c => new SidebarChat(c, this)).ToArray();
    }

    internal void RefreshTitle(string chatId) => Guard(() =>
    {
        if (Chat?.Id == chatId && Host.Store.GetChat(chatId) is { } updated && updated.AgentId == Agent.Id)
        {
            Chat = Chat with { Name = updated.Name };
            OnPropertyChanged(nameof(Header));
        }
        UpdateSidebar();
    });

    private void UpdateSidebar()
    {
        _search?.Cancel();
        Recent = FindChats(Agent.Id, Search, ShowArchived);
    }

    partial void OnShowArchivedChanged(bool value)
    {
        UpdateSidebar();
        Changed(nameof(HistoryHeading), nameof(EmptyHistory));
    }

    partial void OnRecentChanged(IReadOnlyList<SidebarChat> value) => Changed(nameof(HasHistory), nameof(EmptyHistory));
    partial void OnDraftChanged(string value)
    {
        if (SkillOnly && !ShowSkillOnly) SkillOnly = false;
        Changed(nameof(CanSend), nameof(ShowSkillOnly), nameof(HasChatExtras), nameof(ShowQueue));
    }
    partial void OnNoticeChanged(string? value) => Changed(nameof(HasNotice));
    partial void OnPageChanged(string value)
    {
        if (value != "Chat")
        {
            LeaveConversation();
            Computer?.Stop();
            StopChrome();
        }
        Changed(nameof(InChat), nameof(Header), nameof(CanRetryLast), nameof(ComposerHint));
    }

    partial void OnChatChanged(ChatSpec? oldValue, ChatSpec? newValue)
    {
        if (oldValue?.Id != newValue?.Id || oldValue?.StorageId != newValue?.StorageId ||
            oldValue?.SessionId != newValue?.SessionId || oldValue?.CreatedAt != newValue?.CreatedAt ||
            newValue?.Archived == true) LeaveConversation();
        QueueChanged();
        OnPropertyChanged(nameof(CanRetryLast));
        if (BrowsingHistory && (newValue?.Id != oldValue?.Id || newValue?.Archived != oldValue?.Archived))
            ShowHistory(null);
        Changed(nameof(ImportedDialogue), nameof(ToolLabel), nameof(ToolHint), nameof(HasProviderOverride), nameof(ModelPickerHeading));
        Changed(nameof(HasReasoningChoice), nameof(ReasoningLabel));
        if (oldValue?.Id != newValue?.Id || newValue?.Archived == true) Computer?.Stop();
        if (newValue == null || _tab?.BindTools(newValue).Count == 0) StopChrome();
    }

    partial void OnAgentChanged(AgentProfile oldValue, AgentProfile newValue)
    {
        if (oldValue?.Id != newValue.Id) LeaveConversation();
        if (oldValue?.Id != newValue.Id) Computer?.EnableAgent(null);
        if (oldValue?.Id != newValue.Id || !newValue.ToolsEnabled ||
            newValue.DisabledTools?.Contains("chrome_tab") == true) StopChrome();
    }

    partial void OnProviderChanged(ProviderProfile oldValue, ProviderProfile newValue)
    {
        if (oldValue?.Id != newValue.Id) PauseQueue();
        if (oldValue?.Id != newValue.Id) Computer?.Stop();
        if (oldValue?.Id != newValue.Id) StopChrome();
    }
    partial void OnApprovalChanged(ToolApproval? value) => Changed(nameof(HasApproval), nameof(HasStatus),
        nameof(ApprovalTool), nameof(ApprovalWarning), nameof(ApprovalArguments));
    partial void OnPendingToolChanged(ForegroundTool? value) => OnPropertyChanged(nameof(MoveTime));
    partial void OnStatusChanged(string? value) => Changed(nameof(HasStatus));
    partial void OnBusyChanged(bool value) => Changed(nameof(CanSend), nameof(Welcome), nameof(HasStatus),
        nameof(ToolLabel), nameof(ToolHint), nameof(ShowQueue), nameof(CanRetryLast), nameof(ComposerHint));

    public void Refresh()
    {
        Agents = Host.Store.Agents();
        Providers = Host.Store.Providers();
        Agent = Host.CurrentAgent;
        InteractiveAnswers = Host.Store.Setting("openui:" + Agent.Id) == "1";
        if (Chat != null) Chat = Host.Store.GetChat(Chat.Id);
        if (Chat?.AgentId != Agent.Id && Chat != null) Chat = null;
        Provider = Host.Provider(Chat?.ProviderId ?? Agent.ProviderId);
        Changed(nameof(HasReasoningChoice), nameof(ReasoningLabel));
        UpdateSidebar();
        Context.Reload();
        QueueChanged();
        Changed(nameof(Header), nameof(Greeting), nameof(HasChat), nameof(LocalConversation), nameof(HasReceived),
            nameof(HistoryHeading), nameof(EmptyHistory), nameof(SelectionLabel), nameof(ToolHint), nameof(MoveTime),
            nameof(ModelPickerHeading), nameof(PinLabel), nameof(ArchiveLabel), nameof(CanUseComputer), nameof(CanRenderAnswers),
            nameof(MobileChat), nameof(HasComposer), nameof(Welcome),
            nameof(Archived), nameof(CanSend), nameof(ModelLabel), nameof(ShowSetup), nameof(ContextLabel), nameof(ToolLabel),
            nameof(VoiceReady), nameof(CanDictate), nameof(HasAdvisor), nameof(ShowSkillOnly), nameof(HasChatExtras), nameof(AdvisorLabel));
    }

    public void Report(string? message, bool error = true)
    {
        Error = error && !string.IsNullOrEmpty(message);
        Notice = message;
    }

    public async Task GuardAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Report(ex.Message); }
    }

    public void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) { Report(ex.Message); }
    }

    [RelayCommand] private void Dismiss() => Report(null);
    [RelayCommand] private void ToggleSidebar() => SidebarOpen = !SidebarOpen;
    [RelayCommand] private void ToggleArchived() => ShowArchived = !ShowArchived;

    [RelayCommand]
    private void ToggleContext()
    {
        if (!InspectorOpen) Context.Reload();
        InspectorOpen = !InspectorOpen;
        if (Compact) SidebarOpen = false;
    }

    [RelayCommand]
    public void Navigate(string page)
    {
        if (Compact) SidebarOpen = false;
        if (page != "Chat") InspectorOpen = false;
        Report(null);
        Page = page;
        UpdateSidebar();
        if (InChat) FocusRequested?.Invoke();
    }

    [RelayCommand]
    private void ChooseAgent(AgentProfile profile) => SelectAgent(profile.Id);

    public void SelectAgent(string id)
    {
        SaveDraft();
        Host.SelectAgent(id);
        Agent = Host.Agent(id);
        ShowArchived = false;
        Search = "";
        SelectChat(null, save: false);
    }

    [RelayCommand]
    private void ChooseProvider(ProviderProfile profile) => Guard(() =>
    {
        if (Chat != null) Host.Runtime.SetChatProvider(Chat, profile);
        else Host.SaveAgent(Host.Agent(Agent.Id) with { ProviderId = profile.Id, FallbackProviderId = null });
        Refresh();
        FocusRequested?.Invoke();
    });

    [RelayCommand]
    private void UseAgentDefault() => Guard(() =>
    {
        if (Chat is not { ProviderId: not null } chat) return;
        Host.Runtime.SetChatProvider(chat, null);
        Refresh();
        FocusRequested?.Invoke();
    });

    private string DraftKey => Chat?.Id ?? "new:" + Agent.Id;
    private void SaveDraft()
    {
        if (Draft.Length == 0 && !HasFiles) _drafts.Remove(DraftKey);
        else _drafts[DraftKey] = (Draft, [.. Attachments], SkillOnly, _nextTools);
    }

    [RelayCommand]
    public void NewChat()
    {
        ShowArchived = false;
        Search = "";
        SelectChat(null);
    }

    [RelayCommand] private void OpenChat(SidebarChat item) => Guard(() => SelectChat(Host.Chat(item.Spec.Id)));

    public void SelectChat(ChatSpec? chat, bool save = true) => LoadChat(chat, save, navigate: true);

    internal void ForgetSessions(IReadOnlySet<string> deleted)
    {
        foreach (var id in deleted)
        {
            _drafts.Remove(id);
            ForgetFollowUps(id);
        }
        if (Chat != null && deleted.Contains(Chat.Id))
            LoadChat(null, save: false, navigate: false);
        else Refresh();
    }

    private void LoadChat(ChatSpec? chat, bool save, bool navigate)
    {
        LeaveConversation();
        if (BrowsingHistory) ShowHistory(null);
        if (save && _ready) SaveDraft();
        if (chat != null && Agent.Id != chat.AgentId) Host.SelectAgent(chat.AgentId);
        Chat = chat;
        _run = chat == null ? null : Host.Runtime.Find(chat.Id);
        Approval = null;
        Busy = _run != null;
        Status = _run?.Snapshot.Status;
        PendingTool = _run?.Snapshot.Foreground;
        Context.Reset();
        if (navigate) Navigate("Chat");
        Refresh();
        Attachments.Clear();
        Draft = "";
        SetNextTools(null);
        if (_drafts.TryGetValue(DraftKey, out var saved))
        {
            Draft = saved.Draft;
            SkillOnly = saved.SkillOnly;
            SetNextTools(saved.Tools);
            foreach (var file in saved.Files) Attachments.Add(file);
        }
        Host.Store.SetSetting("last-chat:" + Agent.Id, chat?.Id);
        LoadMessages(reset: true);
        if (_run != null)
        {
            Approval = _run.Snapshot.Approval;
            Observe(_run);
        }
        else
        {
            var last = chat == null ? null : Host.Store.Runs(chat.Id).OrderByDescending(r => r.StartedAt).FirstOrDefault();
            _lastRunChatId = last?.ChatId;
            OnPropertyChanged(nameof(CanRetryLast));
            if (last is { State: RunState.Failed or RunState.Interrupted }) Report(last.Error);
        }
        if (navigate)
        {
            ScrollRequested?.Invoke(true);
            FocusRequested?.Invoke();
        }
    }

    public void Dispose()
    {
        _queueRun = null;
        _followUps.Clear();
        _lifetime.Cancel();
        _nextProject?.Dispose();
        StopChrome();
        if (Computer != null) _ = CloseComputerAsync();
        _search?.Dispose();
        _lifetime.Dispose();
    }
}
