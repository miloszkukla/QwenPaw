using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.ViewModels;

public sealed class FollowUpDraft(ShellModel shell, string text, bool scroll) : ObservableObject
{
    public ShellModel Shell => shell;
    public string Text { get; } = text;
    public string Preview { get; } = TextBounds.Clip(text, 200).Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ');
    public bool CanMoveEarlier { get; internal set => SetProperty(ref field, value); }
    public bool CanMoveLater { get; internal set => SetProperty(ref field, value); }
    internal bool Scroll => scroll;
}

public sealed partial class ShellModel
{
    // Only the foreground visit that admitted a run can chain a follow-up to it.
    // Leaving the chat keeps the unsent text but drops the automatic send.
    private readonly record struct QueueKey(string Agent, string Chat, string Storage, string Session, DateTimeOffset Created);
    private readonly Dictionary<QueueKey, FollowUpDraft[]> _followUps = [];
    private LiveRun? _queueRun;
    private long _visit;

    private QueueKey? QueueTarget => Chat is { Archived: false } chat && LocalConversation && chat.AgentId == Agent.Id
        ? new(chat.AgentId, chat.Id, chat.StorageId, chat.SessionId, chat.CreatedAt) : null;

    public IReadOnlyList<FollowUpDraft> FollowUps =>
        QueueTarget is { } key && _followUps.TryGetValue(key, out var saved) ? saved : [];
    public bool HasFollowUps => FollowUps.Count > 0;
    internal int UnsentCount => _followUps.Values.Sum(items => items.Length);
    public bool QueuePaused => HasFollowUps && _queueRun == null;
    private bool QueueAvailable => InChat && Busy && _queueRun is { SupportsFollowUp: true } && _queueRun == _run &&
        QueueTarget != null && !HasFiles;
    public bool ShowQueue => QueueAvailable && !string.IsNullOrWhiteSpace(Draft);
    private static string QueueShortcut => OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
    public string ComposerHint => QueueAvailable ? Loc.Format("FollowUp.Shortcut", QueueShortcut) :
        Loc.Get(Busy ? "Chat.StopTip" : "Chat.ComposerHint");
    public string QueueHint => Loc.Format("FollowUp.Hint", QueueShortcut);
    private string QueueMode => Loc.Get(_queueRun?.FollowUpUsesScroll == true ? "Shell.ScrollOnly" : "Shell.ChatOnly");
    public string QueueLabel => Loc.Format("FollowUp.Add", QueueMode);
    public string QueueHeading => QueuePaused ? Loc.Format("FollowUp.Held", FollowUps.Count) :
        Loc.Format("FollowUp.Waiting", FollowUps.Count, QueueMode);

    private void QueueChanged() => Changed(nameof(FollowUps), nameof(HasFollowUps), nameof(QueuePaused),
        nameof(ShowQueue), nameof(QueueHeading), nameof(QueueLabel), nameof(HasChatExtras), nameof(ComposerHint), nameof(QueueHint));

    [RelayCommand]
    internal void PauseQueue()
    {
        if (_queueRun == null) return;
        _queueRun = null;
        QueueChanged();
    }

    private void LeaveConversation()
    {
        _visit++;
        PauseQueue();
    }

    private void ForgetFollowUps(string chatId)
    {
        foreach (var key in _followUps.Keys.Where(k => k.Chat == chatId).ToArray()) _followUps.Remove(key);
        if (Chat?.Id == chatId) QueueChanged();
    }

    private void Remember(QueueKey key, FollowUpDraft[] entries)
    {
        for (int i = 0; i < entries.Length; i++)
        {
            entries[i].CanMoveEarlier = i > 0;
            entries[i].CanMoveLater = i < entries.Length - 1;
        }
        if (entries.Length == 0) _followUps.Remove(key);
        else _followUps[key] = entries;
        QueueChanged();
    }

    [RelayCommand]
    private void QueueMessage()
    {
        if (!ShowQueue || QueueTarget is not { } key || _queueRun is not { } run || run.Snapshot.IsTerminal) return;
        var text = Draft.Trim();
        if (text.StartsWith('/') || HasToolSelection || SkillOnly || SharingChrome || HasAdvisor ||
            _pairingSecret != null && text.Contains(_pairingSecret, StringComparison.Ordinal))
        {
            Report(Loc.Get("FollowUp.TextOnly"));
            return;
        }
        if (text.Length > 16384 || UnsentCount >= 50)
        {
            Report(Loc.Get("FollowUp.Limit"));
            return;
        }
        Remember(key, [.. FollowUps, new(this, text, run.FollowUpUsesScroll)]);
        Draft = "";
        _drafts.Remove(DraftKey);
        Report(null);
        FocusRequested?.Invoke();
    }

    [RelayCommand] private void EarlierFollowUp(FollowUpDraft item) => MoveFollowUp(item, -1);
    [RelayCommand] private void LaterFollowUp(FollowUpDraft item) => MoveFollowUp(item, 1);

    private void MoveFollowUp(FollowUpDraft item, int direction)
    {
        if (QueueTarget is not { } key || !_followUps.TryGetValue(key, out var items)) return;
        int from = Array.IndexOf(items, item);
        int to = from + direction;
        if (from < 0 || to < 0 || to >= items.Length) return;
        var reordered = items.ToArray();
        (reordered[to], reordered[from]) = (reordered[from], reordered[to]);
        Remember(key, reordered);
    }

    [RelayCommand]
    private void RemoveFollowUp(FollowUpDraft item)
    {
        if (QueueTarget is not { } key || !FollowUps.Contains(item)) return;
        Remember(key, FollowUps.Where(entry => entry != item).ToArray());
    }

    [RelayCommand]
    private void EditFollowUp(FollowUpDraft item)
    {
        if (!InChat || !FollowUps.Contains(item)) return;
        if (Draft.Length > 0 || HasFiles || HasToolSelection || SkillOnly || SharingChrome || HasAdvisor)
        {
            Report(Loc.Get("FollowUp.SaveDraft"));
            return;
        }
        PauseQueue();
        RemoveFollowUp(item);
        bool recall = item.Scroll && Agent.ToolsEnabled;
        PlainChat = !recall;
        ScrollOnly = recall;
        Draft = item.Text;
        Report(null);
        FocusRequested?.Invoke();
    }

    private void ContinueQueue(LiveRun previous)
    {
        if (_queueRun != previous) return;
        _queueRun = null;
        if (QueueTarget is not { } key || !_followUps.TryGetValue(key, out var items)) return;
        if (!previous.CanContinueQueue || !InChat || Busy || _run != null || HasToolSelection ||
            SkillOnly || SharingChrome || HasAdvisor || Lifetime.IsCancellationRequested)
        {
            QueueChanged();
            return;
        }

        LiveRun next;
        try
        {
            next = Host.Runtime.StartFollowUp(previous, items[0].Text);
        }
        catch
        {
            QueueChanged();
            Report(Loc.Get("FollowUp.Changed"));
            return;
        }
        // Admission saved the prompt. Leave the unrelated composer and its
        // attachments alone, even if a subsequent refresh fails.
        _queueRun = next;
        Remember(key, items[1..]);
        ObserveStartedTurn(next);
    }
}
