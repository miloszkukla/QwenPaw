using CommunityToolkit.Mvvm.Input;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    private string[]? _nextTools;
    public bool HasToolSelection => _nextTools != null;
    public string SelectionLabel => Loc.Format("Shell.NextMessage", string.Join(", ", _nextTools ?? []));

    private void SetNextTools(string[]? names)
    {
        _nextTools = names;
        Changed(nameof(HasToolSelection), nameof(SelectionLabel), nameof(HasChatExtras),
            nameof(ToolHint), nameof(ToolLabel), nameof(ShowSkillOnly));
    }

    [RelayCommand]
    private void ClearTools() => SetNextTools(null);

    [RelayCommand]
    private Task ChooseToolsAsync() => GuardAsync(async () =>
    {
        if (Busy || Archived || !Agent.ToolsEnabled || Chat != null && !LocalConversation ||
            HasAdvisor || SkillOnly || SharingChrome)
            throw new InvalidOperationException(Loc.Get("ChatTools.ToolsUnavailable"));
        var choices = Host.SelectableTools(Agent.Id);
        if (choices.Count == 0) throw new InvalidOperationException(Loc.Get("ChatTools.NoSelectableTools"));
        var key = DraftKey;
        var selected = await Actions.ChooseToolsAsync(choices, _nextTools ?? [], Lifetime);
        if (selected == null || key != DraftKey || Busy || !InChat || Archived) return;
        ToolSelection.Check(Host.SelectableTools(Agent.Id), selected);
        SetNextTools(selected);
        FocusRequested?.Invoke();
    });
}
