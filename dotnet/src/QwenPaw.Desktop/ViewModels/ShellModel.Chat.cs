using CommunityToolkit.Mvvm.Input;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Inbox;
using QwenPaw.Runtime;
using QwenPaw.Visual;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    internal event Action<RunSnapshot>? ObservedRun;

    private readonly Dictionary<(string Agent, ProviderProfile Provider), VisualEffort> _visual = [];

    public VisualEffort? VisualMode => Host.Runtime.Visual.SupportsImages(Provider) &&
        _visual.TryGetValue((Agent.Id, Provider), out var value) ? value : null;

    public async Task<bool> EnableVisualAsync(VisualEffort effort, CancellationToken token)
    {
        var target = (Agent.Id, Provider);
        _visual.Remove(target);
        if (!await Host.Runtime.ProbeImagesAsync(target.Provider, token, target.Id)) return false;
        token.ThrowIfCancellationRequested();
        _visual[target] = effort;
        return true;
    }

    public void DisableVisual() => _visual.Remove((Agent.Id, Provider));

    public bool HasAdvisor => Host.ActiveAdvisor(Chat) != null;
    public bool ShowSkillOnly => Draft.AsSpan().TrimStart().StartsWith("/[") && Draft.Contains(']') &&
        (SkillOnly || !PlainChat && !ScrollOnly && !HasAdvisor && !HasToolSelection);
    public bool HasChatExtras => HasFiles || HasAdvisor || ShowSkillOnly || SharingChrome || HasToolSelection || HasFollowUps;
    public string AdvisorLabel
    {
        get
        {
            if (!HasAdvisor) return "";
            var settings = Host.Advice(Agent.Id);
            return Loc.Format("ChatActions.AdvisorModels", settings.ResolveAdvisor(Provider.Id), settings.ResolveWorker(Provider.Id));
        }
    }

    [RelayCommand]
    private void EndAdvice() => Guard(() =>
    {
        if (Chat == null || Busy) return;
        Host.AdvisorCommand(Chat, "off");
        Refresh();
    });

    public void PrepareMode(string mode)
    {
        if (Busy || Archived || HasFiles)
        {
            Report(Loc.Get("ChatActions.ChooseIdleChat"));
            return;
        }
        if (PlainChat || ScrollOnly || HasToolSelection || !Agent.ToolsEnabled)
        {
            Report(Loc.Format("ChatActions.ModeNeedsTools", Loc.Get("Shell.ToolsOn")));
            return;
        }
        if (mode == "advisor" && !Host.Advice(Agent.Id).Enabled)
        {
            Navigate("Goals and missions");
            Report(Loc.Get("ChatActions.EnableAdvisor"), false);
            return;
        }
        var text = Draft;
        if (text.StartsWith("/goal ") || text.StartsWith("/mission ") || text.StartsWith("/advisor "))
            text = text[(text.IndexOf(' ') + 1)..];
        Navigate("Chat");
        Prompt("/" + mode + " " + text);
    }

    public void PrepareSkill(string name)
    {
        if (Busy || Archived || PlainChat || ScrollOnly || !Agent.ToolsEnabled || Agent.DisabledTools?.Contains("read_skill") == true)
        {
            Report(Loc.Format("ChatActions.SkillNeedsTools", Loc.Get("Shell.ToolsOn")));
            return;
        }
        var text = Draft;
        int close = text.IndexOf(']');
        if (text.StartsWith("/[", StringComparison.Ordinal) && close > 2)
            text = text[(close + 1)..].TrimStart();
        Navigate("Chat");
        Prompt($"/[{name}] " + text);
    }

    public async Task RunLoopActionAsync(string command)
    {
        if (Busy || Archived || HasFiles || !string.IsNullOrWhiteSpace(Draft))
            throw new InvalidOperationException(Loc.Get("ChatActions.SaveDraft"));
        Navigate("Chat");
        Prompt(command);
        await SendCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void Prompt(string text)
    {
        Draft = text;
        FocusRequested?.Invoke();
    }

    internal bool StageInteractiveReply(MessageModel source, string text)
    {
        if (!CanRenderAnswers || !InChat || Busy || Archived || !Messages.Contains(source) ||
            !source.HasMarkdown || HasFiles || !string.IsNullOrWhiteSpace(Draft)) return false;
        text = text.Trim();
        if (text.Length == 0) return false;
        // Generated replies are literal user text, even when they start with a command name.
        Prompt(text.StartsWith('/') ? "/" + text : text);
        Report(Loc.Get("ChatActions.ReviewDraft"), false);
        return true;
    }

    [RelayCommand] private void RemoveFile(Attachment file) => Attachments.Remove(file);

    [RelayCommand]
    private Task CaptureScreenAsync() => GuardAsync(async () =>
    {
        var (key, selected) = (DraftKey, Provider);
        bool Current() => InChat && !Busy && !HasAdvisor && (Chat == null || LocalConversation && !Archived)
            && key == DraftKey && selected == Provider && !Lifetime.IsCancellationRequested;
        if (!Current()) throw new InvalidOperationException(Loc.Get("ChatActions.LocalChatOnly"));
        if (selected.TextOnlyTransport) throw new InvalidOperationException(Loc.Get("ChatActions.ImageModel"));
        if (Attachments.Count >= 10) throw new InvalidOperationException(Loc.Get("ChatActions.AttachmentLimit"));
        var attachment = await Actions.CaptureScreenAsync(ModelLabel, Current, Lifetime);
        if (attachment == null || !Current()) return;
        if (Attachments.Count >= 10) throw new InvalidOperationException(Loc.Get("ChatActions.AttachmentLimit"));
        Attachments.Add(attachment);
    });

    [RelayCommand]
    private Task AddFilesAsync() => GuardAsync(async () =>
    {
        var key = DraftKey;
        var picked = await Actions.PickFilesAsync();
        if (key != DraftKey) return;
        if (picked.Count + Attachments.Count > 10) throw new ArgumentException(Loc.Get("ChatActions.AttachmentLimit"));
        foreach (var file in picked) Attachments.Add(file);
    });

    [RelayCommand]
    private Task DictateAsync() => GuardAsync(async () =>
    {
        var (key, agent) = (DraftKey, Agent.Id);
        if (!CanDictate || Host.Voice(agent) is not { } settings || TranscribeCommand.IsRunning) return;
        bool Current() => !Lifetime.IsCancellationRequested && InChat && Agent.Id == agent && DraftKey == key &&
            CanDictate && Host.Voice(agent) == settings;
        using var recording = CancellationTokenSource.CreateLinkedTokenSource(Lifetime);
        void DraftChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName is nameof(Chat) or nameof(Agent) or nameof(Page) &&
                (!InChat || DraftKey != key || Agent.Id != agent || Archived)) recording.Cancel();
        }
        PropertyChanged += DraftChanged;
        try
        {
            var text = await Actions.DictateAsync(settings, Current, recording.Token);
            if (string.IsNullOrEmpty(text) || recording.IsCancellationRequested || !Current()) return;
            Draft = Draft.Length == 0 ? text : Draft + "\n" + text;
            FocusRequested?.Invoke();
        }
        finally { PropertyChanged -= DraftChanged; }
    });

    [RelayCommand(IncludeCancelCommand = true)]
    private Task TranscribeAsync(CancellationToken cancellationToken) => GuardAsync(async () =>
    {
        var key = DraftKey;
        var voice = Host.Voice(Agent.Id);
        if (voice == null || await Actions.PickAudioAsync() is not { } path || key != DraftKey) return;
        if (voice.Remote is { } remote && !await Actions.ConfirmAsync(Loc.Get("ChatActions.TranscribeTitle"),
            Loc.Format("ChatActions.TranscribeDetails", Path.GetFileName(path), remote.BaseUrl, remote.Model), Loc.Get("ChatActions.Transcribe"))) return;
        if (key != DraftKey || voice != Host.Voice(Agent.Id)) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Lifetime);
        var text = await voice.CreateClient().TranscribeFileAsync(path, stop.Token);
        stop.Token.ThrowIfCancellationRequested();
        static string Append(string draft, string transcript) => draft.Length == 0 ? transcript : draft + "\n" + transcript;
        if (key == DraftKey)
        {
            Draft = Append(Draft, text);
            FocusRequested?.Invoke();
        }
        else
        {
            var old = _drafts.GetValueOrDefault(key);
            _drafts[key] = (Append(old.Draft ?? "", text), old.Files ?? [], old.SkillOnly, old.Tools);
            Report(Loc.Get("ChatActions.TranscriptInDraft"), false);
        }
    });

    [RelayCommand]
    private void MoreMessages() => Guard(() =>
    {
        if (Chat == null || !HasPrevious || Messages.Count == 0) return;
        var before = Host.Store.HistoryPage(Chat.Id, Messages[0].Id, limit: 51);
        HasPrevious = before.Count > 50;
        for (int i = before.Count - 1; i >= (HasPrevious ? 1 : 0); i--)
            Messages.Insert(0, new(before[i], this));
    });

    private void LoadMessages(bool reset = false)
    {
        if (reset) Messages.Clear();
        var items = Chat == null ? [] : Host.Store.HistoryPage(Chat.Id, limit: 51);
        int skip = items.Count > 50 ? 1 : 0;
        int offset = 0;
        if (skip > 0 && !reset)
        {
            for (int i = Messages.Count - 1; i >= 0; i--)
                if (Messages[i].Id == items[skip].Id) { offset = i; break; }
        }
        if (offset == 0) HasPrevious = skip > 0;
        for (int i = skip; i < items.Count; i++)
        {
            int index = offset + i - skip;
            var raw = items[i];
            if (index < Messages.Count && Messages[index].Id == raw.Id)
            {
                if (Messages[index].Raw != raw) Messages[index].Update(raw);
            }
            else
            {
                while (Messages.Count > index) Messages.RemoveAt(Messages.Count - 1);
                Messages.Add(new(raw, this));
            }
        }
        while (Messages.Count > offset + items.Count - skip) Messages.RemoveAt(Messages.Count - 1);
    }

    [RelayCommand]
    private async Task SendAsync()
    {
        if (!CanSend) return;
        Latest();
        await GuardAsync(async () =>
        {
            var input = Draft.Trim();
            Report(null);
            if (_pairingSecret != null && input.Contains(_pairingSecret, StringComparison.Ordinal))
                throw new InvalidOperationException(Loc.Get("ChatActions.ProtectPairingCode"));
            if (SharingChrome && (input.StartsWith('/') || PlainChat || ScrollOnly || SkillOnly || HasAdvisor))
                throw new InvalidOperationException(Loc.Get("ChatActions.EndChromeSharing"));
            if (SkillOnly && (PlainChat || ScrollOnly || HasAdvisor))
                throw new InvalidOperationException(Loc.Format("ChatActions.RestoreTools", Loc.Get("Chat.SkillOnly"), Loc.Get("Shell.ToolsOn")));
            if (HasToolSelection && input.StartsWith('/') && !input.StartsWith("//", StringComparison.Ordinal))
                throw new InvalidOperationException(Loc.Get("ChatActions.ClearToolSelection"));
            if (!HasToolSelection && !HasFiles && input.StartsWith('/'))
            {
                if (input == "/new")
                {
                    var previous = Chat;
                    var fresh = previous == null ? null : await Host.NewConversationAsync(previous, Lifetime);
                    if (Chat?.Id != previous?.Id) return;
                    Draft = "";
                    SelectChat(fresh);
                    return;
                }
                if (input == "/clear" && Chat is { } target)
                {
                    if (!await Actions.ConfirmAsync(Loc.Get("ChatActions.ClearTitle"),
                        Loc.Get("ChatActions.ClearWarning"), Loc.Get("ChatActions.ClearChat")) ||
                        Chat?.Id != target.Id) return;
                    input = "/clear --confirm";
                }
                if (input.StartsWith("/model ", StringComparison.Ordinal) && Chat == null &&
                    input.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(1) is not ("info" or "list" or "help" or "-h"))
                    Chat = Host.CreateChat(Agent.Id);
                if (input == "/advisor on" && Chat == null && Host.Advice(Agent.Id).Enabled)
                {
                    if (PlainChat || ScrollOnly) throw new InvalidOperationException(Loc.Format("ChatActions.AdvisorNeedsTools", Loc.Get("Shell.ToolsOn")));
                    _drafts.Remove(DraftKey);
                    Chat = Host.CreateChat(Agent.Id);
                    Host.Store.SetSetting("last-chat:" + Agent.Id, Chat.Id);
                }
                var commandChat = Chat?.Id;
                var answer = await Host.ChatCommandAsync(Chat ?? ChatSpec.Create(Agent.Id), input, Lifetime);
                if (commandChat != Chat?.Id) return;
                if (answer != null)
                {
                    if (Draft.Trim() == input || Draft.Trim() == "/clear" && input == "/clear --confirm") Draft = "";
                    if (input == "/clear --confirm" || input.StartsWith("/load_history --confirm ", StringComparison.Ordinal))
                    {
                        Context.Reset();
                        LoadMessages();
                    }
                    Refresh();
                    Context.Show(answer);
                    InspectorOpen = true;
                    return;
                }
            }
            var advice = HasAdvisor || input.StartsWith("/advisor ", StringComparison.Ordinal) ? Host.Advice(Agent.Id) : null;
            var worker = advice?.ResolveWorker(Provider.Id) ?? Provider.Id;
            if (!Host.Models.IsReadyFor(Host.Provider(worker)) ||
                advice != null && !Host.Models.IsReadyFor(Host.Provider(advice.ResolveAdvisor(Provider.Id))))
            {
                Navigate("Models");
                return;
            }
            var key = DraftKey;
            Chat ??= Host.CreateChat(Agent.Id);
            if (_nextProject is { } project)
            {
                var text = input.StartsWith("//", StringComparison.Ordinal) ? input[1..] : input;
                var projectRun = Host.StartProjectTurn(project, Chat.Id, text, HasFiles ? [.. Attachments] : null);
                _nextProject = null;
                _ = ReleaseProjectAsync(project, projectRun);
                ShowStartedTurn(key, projectRun);
                return;
            }
            var options = _nextTools != null ? RunOptions.SelectTools(_nextTools) :
                SkillOnly ? RunOptions.SkillOnly() : ScrollOnly ? RunOptions.ScrollOnly() :
                PlainChat ? new RunOptions(AllowDelegation: false, EnableTools: false, IncludeWorkspace: false) :
                new RunOptions(VisualEffort: worker == Provider.Id ? VisualMode : null);
            if (InteractiveAnswers && !SkillOnly && !HasToolSelection && !input.StartsWith('/'))
                options = options with { InteractiveAnswers = true };
            var run = Host.StartTurn(Chat.Id, input, HasFiles ? [.. Attachments] : null, WithChrome(options));
            ShowStartedTurn(key, run, !input.StartsWith('/') && !SharingChrome && !HasToolSelection && !SkillOnly);
        });
    }

    private void ShowStartedTurn(string key, LiveRun run, bool ordinary = false)
    {
        _drafts.Remove(key);
        SetNextTools(null);
        Draft = "";
        Attachments.Clear();
        _queueRun = ordinary && !HasFollowUps && run.SupportsFollowUp ? run : null;
        ObserveStartedTurn(run);
    }

    private void ObserveStartedTurn(LiveRun run)
    {
        _run = run;
        Busy = true;
        QueueChanged();
        Status = Loc.Get("ChatActions.PreparingContext");
        Host.Store.SetSetting("last-chat:" + Agent.Id, run.Snapshot.Info.ChatId);
        ShowArchived = false;
        Refresh();
        LoadMessages();
        ScrollRequested?.Invoke(true);
        Observe(run);
    }

    private void Observe(LiveRun run)
    {
        var info = run.Snapshot.Info;
        if (_observing.GetValueOrDefault(info.ChatId) == info.Id) return;
        _observing[info.ChatId] = info.Id;
        _ = GuardAsync(() => WatchAsync(run, Lifetime));
    }

    private async Task WatchAsync(LiveRun run, CancellationToken token)
    {
        var info = run.Snapshot.Info;
        int saved = -1;
        try
        {
            await foreach (var frame in run.WatchAsync(token))
            {
                if (token.IsCancellationRequested) return;
                if (_run != run)
                {
                    if (frame.IsTerminal || frame.Approval != null) UpdateSidebar();
                    continue;
                }
                Approval = frame.Approval;
                Status = frame.Status;
                PendingTool = frame.Foreground;
                if (_queueRun == run && !run.SupportsFollowUp) PauseQueue();
                if (frame.IsTerminal)
                {
                    ObservedRun?.Invoke(frame);
                    StopChrome();
                    _run = null;
                    _lastRunChatId = frame.Info.ChatId;
                    Busy = false;
                    LoadMessages();
                    Refresh();
                    if (frame.Info.State == RunState.Failed) Report(frame.Info.Error ?? Loc.Get("ChatActions.ModelFailed"));
                    else if (frame.Info.State == RunState.Cancelled) Report(Loc.Get("ChatActions.Stopped"), false);
                    ScrollRequested?.Invoke(false);
                    ContinueQueue(run);
                    break;
                }
                if (saved != frame.Messages)
                {
                    LoadMessages();
                    saved = frame.Messages;
                    Context.RefreshUsage();
                    OnPropertyChanged(nameof(ContextLabel));
                }
                if (frame.Partial is { } partial)
                {
                    if (Messages.LastOrDefault()?.Id == partial.Id) Messages[^1].Update(partial);
                    else Messages.Add(new(partial, this));
                }
                ObservedRun?.Invoke(frame);
                ScrollRequested?.Invoke(false);
                if (frame.Partial != null) await Task.Delay(32, token);
            }
        }
        finally
        {
            if (_queueRun == run) PauseQueue();
            if (_observing.GetValueOrDefault(info.ChatId) == info.Id) _observing.Remove(info.ChatId);
        }
    }

    [RelayCommand]
    private void Stop()
    {
        PauseQueue();
        StopChrome();
        if (_run?.Snapshot.Info is { } info) Host.Runtime.Stop(info.ChatId, info.Id);
    }

    [RelayCommand]
    private void Offload(string action)
    {
        if (PendingTool is not { } pending || Chat == null || _run?.Snapshot.Info.Id != pending.RunId) return;
        var choice = action switch
        {
            "move" => ToolCallAction.Move,
            "keep" => ToolCallAction.Keep,
            "cancel" => ToolCallAction.Cancel,
            _ => (ToolCallAction?)null
        };
        if (choice == null || !Host.Offloads.Control(Agent.Id, pending.RunId, pending.Id, choice.Value, Chat.Id))
            Report(Loc.Get("ChatActions.OffloadExpired"));
    }

    [RelayCommand]
    private void Decide(string action)
    {
        if (Approval is not { } approval) return;
        if (action != "allow") PauseQueue();
        if (!Host.Tasks.Decide(approval, action == "allow"))
            Report(Loc.Get("ChatActions.ApprovalExpired"));
        Approval = null;
    }

    [RelayCommand]
    private Task RenameAsync() => GuardAsync(async () =>
    {
        if (Chat is not { } target) return;
        string? value = await Actions.AskAsync(Loc.Get("Navigation.RenameChat"), Loc.Get("ChatActions.ChatTitle"), target.Name);
        if (string.IsNullOrWhiteSpace(value)) return;
        Host.Store.UpdateChatDetails(target, name: value.Trim());
        Refresh();
    });

    [RelayCommand]
    private void Pin() => Guard(() =>
    {
        if (Chat == null) return;
        Host.Store.UpdateChatDetails(Chat, pinned: !Chat.Pinned);
        Refresh();
    });

    [RelayCommand]
    private Task ArchiveAsync() => GuardAsync(async () =>
    {
        if (Chat is not { } target) return;
        var saved = await Host.ArchiveConversationAsync(target.Id, !target.Archived);
        if (Chat?.Id != target.Id) { Refresh(); return; }
        if (saved.Archived) NewChat();
        else { ShowArchived = false; Refresh(); }
    });

    [RelayCommand]
    private Task DeleteChatAsync() => GuardAsync(async () =>
    {
        if (Chat is not { } target || !await Actions.ConfirmAsync(Loc.Get("ChatActions.DeleteTitle"),
                Loc.Format("ChatActions.DeleteWarning", target.Name), Loc.Get("ChatActions.Delete"))) return;
        await Host.DeleteConversationAsync(target.Id);
        _drafts.Remove(target.Id);
        ForgetFollowUps(target.Id);
        if (Chat?.Id == target.Id) SelectChat(null, save: false);
        else Refresh();
    });

    [RelayCommand]
    private Task ReceivedFilesAsync() => GuardAsync(async () =>
    {
        if (!LocalConversation || Chat is not { } chat) return;
        await Actions.ShowReceivedAsync(Host.ReceivedFiles(chat.Id),
            file => Host.ReadReceivedAsync(chat.Id, file.Id, Lifetime),
            file => Host.RemoveReceived(chat.Id, file.Id), Lifetime);
        OnPropertyChanged(nameof(HasReceived));
    });

    [RelayCommand]
    private Task SaveToolResultAsync(MessageModel item) => GuardAsync(async () =>
    {
        if (item.LongToolResult && LocalConversation && Messages.Contains(item) &&
            await Actions.SaveAsync("tool-result.md", item.Raw.Text))
            Report(Loc.Get("ChatActions.Exported"), false);
    });

    [RelayCommand]
    private Task ExportAsync() => GuardAsync(async () =>
    {
        if (Chat is { } chat && await Actions.SaveAsync("conversation.md", Host.ExportChat(chat.Id)))
            Report(Loc.Get("ChatActions.Exported"), false);
    });

    [RelayCommand]
    private void Fork(MessageModel item) => Guard(() =>
    {
        if (Chat == null || !item.CanFork) return;
        var child = Host.Store.Fork(Chat.Id, item.Id, "Fork of " + Chat.Name);
        SelectChat(child);
    });

    [RelayCommand]
    private Task CopyAsync(MessageModel item) => GuardAsync(async () =>
    {
        await Actions.CopyAsync(item.Content);
        Report(Loc.Get("ChatActions.Copied"), false);
    });

    [RelayCommand]
    private void Reuse(MessageModel item)
    {
        if (!item.CanReuse) return;
        Draft = item.Content;
        FocusRequested?.Invoke();
    }
}
