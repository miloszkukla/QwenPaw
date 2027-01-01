using CommunityToolkit.Mvvm.Input;
using QwenPaw.Host;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    internal ComputerAccess? Computer { get; private set; }
    public bool CanUseComputer => Computer?.EnabledFor(Agent.Id) == true && Agent.ToolsEnabled &&
        Agent.DisabledTools?.Contains("computer_use") != true && (Chat == null || LocalConversation && !Archived);

    internal void ConfigureComputer(string helper, string digest)
    {
        if (Computer != null) throw new InvalidOperationException(Loc.Get("ChatTools.DisableHelper"));
        Computer = new(Host, Actions, helper, digest);
        OnPropertyChanged(nameof(CanUseComputer));
    }

    internal void EnableComputerForAgent(bool enabled)
    {
        Computer?.EnableAgent(enabled ? Agent.Id : null);
        OnPropertyChanged(nameof(CanUseComputer));
    }

    internal async Task DisableComputerAsync()
    {
        if (Computer == null) return;
        await Computer.DisposeAsync();
        Computer = null;
        OnPropertyChanged(nameof(CanUseComputer));
    }

    private async Task CloseComputerAsync()
    {
        try { await Computer!.DisposeAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceError("Could not confirm desktop helper shutdown.");
        }
    }

    [RelayCommand]
    private Task ComputerTaskAsync() => GuardAsync(async () =>
    {
        if (!CanUseComputer || !InChat || Busy || PlainChat || ScrollOnly || SkillOnly || HasToolSelection || HasAdvisor || HasFiles || SharingChrome)
            throw new InvalidOperationException(Loc.Get("ChatTools.ComputerUnavailable"));
        var computer = Computer!;
        var key = DraftKey;
        var provider = Provider;
        if (provider.TextOnlyTransport)
            throw new InvalidOperationException(Loc.Get("ChatTools.ImageModel"));
        var input = await Actions.AskAsync(Loc.Get("Chat.UseComputer"), Loc.Format("ChatTools.DescribeTask", provider.Model), Draft, true);
        if (string.IsNullOrWhiteSpace(input) || key != DraftKey || !InChat || Busy || computer != Computer) return;
        if (!await Actions.ConfirmAsync(Loc.Get("ChatTools.StartComputerTask"),
            Loc.Format("ChatTools.ComputerWarning", provider.Name, provider.Model) + "\n\n" + input,
            Loc.Get("ChatTools.StartTask")) || key != DraftKey || !InChat || Busy || computer != Computer || !CanUseComputer) return;
        Chat ??= Host.CreateChat(Agent.Id, providerId: provider.Id);
        ShowStartedTurn(key, computer.Start(Chat, provider, input));
    });
}
