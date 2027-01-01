using CommunityToolkit.Mvvm.Input;
using QwenPaw.Coding;
using QwenPaw.Host;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ShellModel
{
    private string[]? _nextTools;
    private ProjectAccess? _nextProject;
    public bool HasToolSelection => _nextTools != null || _nextProject != null;
    public string SelectionLabel => _nextProject != null ? Loc.Format("Coding.Next", _nextProject.Directory) :
        Loc.Format("Shell.NextMessage", string.Join(", ", _nextTools ?? []));

    private void SetNextTools(string[]? names, ProjectAccess? project = null)
    {
        _nextProject?.Dispose();
        _nextProject = project;
        _nextTools = names;
        Changed(nameof(HasToolSelection), nameof(SelectionLabel), nameof(HasChatExtras),
            nameof(ToolHint), nameof(ToolLabel), nameof(ShowSkillOnly));
    }

    [RelayCommand]
    private void ClearTools() => SetNextTools(null);

    internal void PrepareProject(string agentId, string? scope, string path)
    {
        if (Agent.Id != agentId || scope != null && Chat?.Id != scope || Busy || Archived ||
            Chat != null && !LocalConversation || HasAdvisor || SkillOnly || SharingChrome || !Agent.ToolsEnabled)
            throw new InvalidOperationException(Loc.Get("ChatTools.ToolsUnavailable"));
        var selection = new ProjectSelection(Host.Workspace(agentId).Root);
        var lifetime = Lifetime;
        bool Current() => !lifetime.IsCancellationRequested && selection.Get(scope).Primary is
            { Exists: true, IsWorkspace: false } primary && primary.Path == path;
        if (!Current()) throw new InvalidOperationException(Loc.Get("Coding.Changed"));
        SetNextTools(null, Host.OpenProject(agentId, path, Current));
        Navigate("Chat");
    }

    private static async Task ReleaseProjectAsync(ProjectAccess project, LiveRun run)
    {
        try { await run.Completion.ConfigureAwait(false); }
        finally { project.Dispose(); }
    }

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
