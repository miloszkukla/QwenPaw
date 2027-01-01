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
            throw new InvalidOperationException(Loc.Get("ChatTools.ChromeUnavailable"));
        var options = new ChromeOptions(origin).Validate();
        if (Chat == null)
        {
            _drafts.Remove(DraftKey);
            Chat = Host.CreateChat(Agent.Id);
            Host.Store.SetSetting("last-chat:" + Agent.Id, Chat.Id);
        }
        var chat = Host.Chat(Chat.Id);
        if (chat.AgentId != Agent.Id) throw new InvalidOperationException(Loc.Get("ChatTools.AgentChat"));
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
                    Report(Loc.Get("ChatTools.ChromeEnded"), false);
                    return;
                }
                ChromeStatusText = status.State switch
                {
                    ChromeState.Pairing => Loc.Format("ChatTools.ChromePairing", status.Origin,
                        status.ExpiresAt?.ToLocalTime()),
                    ChromeState.Pending => Loc.Format("ChatTools.ChromeReview", status.PendingAction, status.Origin, status.TabId),
                    _ => Loc.Format("ChatTools.ChromeActive", status.Origin, status.TabId)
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
            throw new InvalidOperationException(Loc.Get("ChatTools.ChromePairAgain"));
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
