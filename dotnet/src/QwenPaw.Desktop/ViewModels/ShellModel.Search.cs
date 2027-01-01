using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    // Keep incoming stream frames and the owner's history window separate. Opening a
    // search result must not alter what the model sees or discard an in-flight turn.
    private HistoryWindow? _history;
    private MessageModel[]? _slice;
    private string? _match;
    public bool BrowsingHistory => _history != null;
    public IReadOnlyList<MessageModel> TranscriptMessages => _slice is null ? Messages : _slice;
    public bool CanLookBack => _history?.HasPrevious == true;
    public bool CanLookAhead => _history?.HasNext == true;
    public string HistoryPosition => _history == null ? "" :
        $"#{_history.Messages[0].Seq}–{_history.Messages[^1].Seq}";
    internal event Action<MessageModel>? AnchorRequested;

    internal async Task OpenMatchAsync(MessageHit hit)
    {
        if (hit.Chat.AgentId != Agent.Id) return;
        var owner = Agent.Id;
        var target = (Page, Chat?.Id, _history);
        var token = Lifetime;
        var history = await Host.Store.HistoryAroundAsync(owner, hit.Chat.Id, hit.MessageId, hit.Chat.Archived,
            cancellationToken: token);
        if (token.IsCancellationRequested || owner != Agent.Id || target != (Page, Chat?.Id, _history)) return;
        if (history == null || history.Messages[history.AnchorIndex].Seq != hit.Seq)
            throw new InvalidOperationException(Loc.Get("ChatTools.MessageChanged"));
        ShowArchived = history.Chat.Archived;
        SelectChat(history.Chat);
        _match = hit.MessageId;
        ShowHistory(history);
    }

    private void ShowHistory(HistoryWindow? history)
    {
        _history = history;
        _slice = history?.Messages.Select(row => new MessageModel(row.Message, this)
        {
            IsSearchHit = row.Message.Id == _match
        }).ToArray();
        if (history == null) _match = null;
        Changed(nameof(TranscriptMessages), nameof(BrowsingHistory), nameof(CanLookBack), nameof(CanLookAhead),
            nameof(HistoryPosition), nameof(Welcome), nameof(CanRetryLast));
        if (history != null) AnchorRequested?.Invoke(_slice![history.AnchorIndex]);
    }

    [RelayCommand]
    private Task PageHistoryAsync(string direction) => GuardAsync(async () =>
    {
        var current = _history;
        if (current == null || Chat?.Id != current.Chat.Id) return;
        bool earlier = direction == "earlier";
        var edge = earlier ? current.Previous : current.Next;
        if (edge == null) return;
        var token = Lifetime;
        var page = await Host.Store.HistoryAroundAsync(Agent.Id, current.Chat.Id, edge.MessageId, current.Chat.Archived,
            before: earlier ? 29 : 0, after: earlier ? 0 : 29, cancellationToken: token);
        if (token.IsCancellationRequested || !ReferenceEquals(current, _history)) return;
        if (page == null || page.Messages[page.AnchorIndex].Seq != edge.Seq ||
            page.Messages[page.AnchorIndex].Message.Id != edge.MessageId)
        {
            Latest();
            throw new InvalidOperationException(Loc.Get("ChatTools.MessageUnavailable"));
        }
        ShowHistory(page);
    });

    [RelayCommand]
    private void Latest()
    {
        if (_history == null) return;
        ShowHistory(null);
        ScrollRequested?.Invoke(true);
        FocusRequested?.Invoke();
    }
}
