using CommunityToolkit.Mvvm.Input;
using QwenPaw.Core;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    public bool HasReasoningChoice => !Archived && (Chat == null || LocalConversation) &&
        ChatReasoning.Options(Provider).Count > 0;
    private string? SelectedEffort => Chat == null ? null : ChatReasoning.Preference(Chat, Provider);
    public string ReasoningLabel => Loc.Get("Reasoning.Title") + " · " +
        (SelectedEffort ?? Loc.Get("Reasoning.Default"));

    [RelayCommand]
    private Task ChooseReasoningAsync() => GuardAsync(async () =>
    {
        if (Busy || !HasReasoningChoice) return;
        var (key, chat, model, prior) = (DraftKey, Chat, Provider, SelectedEffort);
        var choice = await Actions.ChooseReasoningAsync(model, prior, Lifetime);
        if (choice == null || Busy || !InChat || !HasReasoningChoice || DraftKey != key ||
            model != Provider || choice == (prior ?? "")) return;
        if (chat == null)
        {
            if (Host.Provider(Host.Agent(Agent.Id).ProviderId) != model) throw new InvalidOperationException(Loc.Get("Reasoning.Changed"));
            chat = Host.CreateChat(Agent.Id);
            _drafts.Remove(key);
            Chat = chat;
            Host.Store.SetSetting("last-chat:" + Agent.Id, chat.Id);
        }
        try { Host.Runtime.SetChatReasoning(chat, model, choice.Length == 0 ? null : choice); }
        finally { Refresh(); }
        FocusRequested?.Invoke();
    });
}
