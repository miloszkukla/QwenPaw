using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPaw.Chrome;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    private ChromeBridge? _tab;
    private string? _pairingSecret;
    [ObservableProperty] public partial string? ChromeStatusText { get; private set; }
    [ObservableProperty] public partial string? ChromeCode { get; private set; }
    public bool SharingChrome => _tab != null;
    public bool PairingChrome => ChromeCode != null;
    partial void OnChromeCodeChanged(string? value) => OnPropertyChanged(nameof(PairingChrome));

    internal void ShareChrome(string origin)
    {
        if (SharingChrome || Busy || PlainChat || ScrollOnly || SkillOnly || HasToolSelection || HasAdvisor || Archived ||
            Chat != null && !LocalConversation || !Agent.ToolsEnabled || Agent.DisabledTools?.Contains("chrome_tab") == true)
            throw new InvalidOperationException("Use an idle local chat with Tools on and Advisor off.");
        var options = new ChromeOptions(origin).Validate();
        if (Chat == null)
        {
            _drafts.Remove(DraftKey);
            Chat = Host.CreateChat(Agent.Id);
            Host.Store.SetSetting("last-chat:" + Agent.Id, Chat.Id);
        }
        var chat = Host.Chat(Chat.Id);
        if (chat.AgentId != Agent.Id) throw new InvalidOperationException("Select a chat belonging to this agent.");
        var bridge = new ChromeBridge();
        var pairing = bridge.Enable(chat, options);
        _tab = bridge;
        _pairingSecret = ChromeCode = pairing.Code;
        Changed(nameof(SharingChrome), nameof(HasChatExtras));
        Navigate("Chat");
        Refresh();
        _ = WatchChromeAsync(bridge, Lifetime);
    }

    private async Task WatchChromeAsync(ChromeBridge bridge, CancellationToken token)
    {
        try
        {
            while (bridge == _tab && !token.IsCancellationRequested)
            {
                var status = bridge.Status;
                if (status.State != ChromeState.Pairing) ChromeCode = null;
                if (status.State is ChromeState.Disconnected or ChromeState.Disabled or ChromeState.Expired)
                {
                    StopChrome();
                    Report("Chrome sharing ended.", false);
                    return;
                }
                ChromeStatusText = status.State switch
                {
                    ChromeState.Pairing => $"Chrome · {status.Origin} · paste this code only into QwenPaw Visible Tab. " +
                        $"Pair by {status.ExpiresAt?.ToLocalTime():T}.",
                    ChromeState.Pending => $"Review {status.PendingAction} in Chrome · {status.Origin} · tab {status.TabId}",
                    _ => $"Chrome · {status.Origin} · tab {status.TabId} · keep the popup open for this turn."
                };
                await Task.Delay(300, token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private RunOptions WithChrome(RunOptions options)
    {
        if (_tab == null) return options;
        if (Chat == null || _tab.BindTools(Host.Chat(Chat.Id)) is not { Count: 1 } tools)
        {
            StopChrome();
            throw new InvalidOperationException("Chrome sharing ended. Pair the tab again to continue.");
        }
        return options with { ScopedTools = [.. options.ScopedTools, .. tools] };
    }

    [RelayCommand]
    private void StopChrome()
    {
        if (_tab == null) return;
        var bridge = _tab;
        _tab = null;
        _pairingSecret = ChromeCode = ChromeStatusText = null;
        Changed(nameof(SharingChrome), nameof(HasChatExtras));
        _ = CloseChromeAsync(bridge);
    }

    private static async Task CloseChromeAsync(ChromeBridge bridge)
    {
        try { await bridge.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceError("Could not confirm Chrome bridge shutdown.");
        }
    }
}
