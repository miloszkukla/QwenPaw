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
        if (Computer != null) throw new InvalidOperationException("Disable the current helper first.");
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
            throw new InvalidOperationException("Choose an idle local chat with Tools on and no staged files or Advisor.");
        var computer = Computer!;
        var key = DraftKey;
        var provider = Provider;
        if (provider.TextOnlyTransport)
            throw new InvalidOperationException("Choose an image-capable model for this task.");
        var input = await Actions.AskAsync("Use this computer", "Describe the task for " + provider.Model, Draft, true);
        if (string.IsNullOrWhiteSpace(input) || key != DraftKey || !InChat || Busy || computer != Computer) return;
        if (!await Actions.ConfirmAsync("Start this computer task?",
            $"Only this task will go to {provider.Name} / {provider.Model}. You will review each action. " +
            "The model can receive application names, window content and screenshots. " +
            "The task and final answer are saved. Switching chats or leaving Chat stops the task.\n\n" + input,
            "Start task") || key != DraftKey || !InChat || Busy || computer != Computer || !CanUseComputer) return;
        Chat ??= Host.CreateChat(Agent.Id, providerId: provider.Id);
        ShowStartedTurn(key, computer.Start(Chat, provider, input));
    });
}
