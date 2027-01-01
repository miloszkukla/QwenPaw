using CommunityToolkit.Mvvm.Input;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    private string? _lastRunChatId;

    public bool CanRetryLast => InChat && !Busy && LocalConversation && HasComposer &&
        !BrowsingHistory && Messages.Count > 0 && Chat != null && Chat.Id == _lastRunChatId;

    [RelayCommand]
    private Task RetryLastAsync() => GuardAsync(async () =>
    {
        if (!CanRetryLast || Chat is not { } target) return;
        var token = Lifetime;
        long visit = _visit;
        bool Current() => !token.IsCancellationRequested && _visit == visit && CanRetryLast &&
            Chat?.Id == target.Id && Agent.Id == target.AgentId;

        var snapshot = await Task.Run(() => Host.Store.ReviewRetry(target, token), token);
        if (!Current()) return;
        string original = snapshot.Request.Text;
        string preview = original.Length > 240 ? TextBounds.Clip(original, 240) + "…" : original;
        string message = Loc.Format("Retry.Explanation", snapshot.PrefixCount, snapshot.Request.Attachments?.Length ?? 0);
        if (!await Actions.ConfirmAsync(Loc.Get("Retry.Title"), message + "\n\n" + preview,
            Loc.Get("Retry.Review")) || !Current()) return;

        var result = await Task.Run(() =>
        {
            using var lease = Host.Runtime.ReserveIdle(target.Id);
            return Host.Store.BranchRetry(snapshot, cancellationToken: token);
        }, token);
        if (token.IsCancellationRequested) return;
        // A stored request may have been entered as literal text via //.
        // Never reinterpret it as a new slash command.
        string text = result.Text.AsSpan().TrimStart().StartsWith("/") ? "/" + result.Text.TrimStart() : result.Text;
        _drafts[result.Chat.Id] = (text, result.Attachments ?? [], false, null);
        if (!Current())
        {
            UpdateSidebar();
            return;
        }
        ShowArchived = false;
        SelectChat(result.Chat);
        Report(Loc.Get("Retry.Draft"), false);
    });
}
