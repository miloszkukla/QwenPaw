using Avalonia.Automation;
using Avalonia.Controls;
using QwenPaw.Coding;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private bool _chatProject;
    private ProjectFork? _fork;

    private async Task CodingAsync()
    {
        var selection = new ProjectSelection(Host.Workspace(_agentId).Root);
        var scope = _chatProject ? _shell.Chat?.Id : null;
        var projects = selection.Get(scope, _fork);
        var enabled = Toggle("Enable local Git operations", projects.Enabled);
        enabled.IsCheckedChanged += async (_, _) => await _shell.GuardAsync(async () =>
        {
            selection.SetEnabled(enabled.IsChecked == true);
            await ReloadAsync();
        });
        var controls = new List<Control> { ActionButton("Select folder", async () =>
        {
            if (await FolderAsync("Choose a trusted project") is not { } path) return;
            selection.Select(path, chatId: scope);
            _fork = null;
            await ReloadAsync();
        }, "primary") };
        if (_fork == null && projects.Primary is { Exists: true, IsWorkspace: false })
        {
            var ask = ActionButton(Loc.Get("Coding.Ask"), () =>
                _shell.PrepareProject(_agentId, scope, projects.Primary.Path));
            AutomationProperties.SetAutomationId(ask, "AskProject");
            ToolTip.SetTip(ask, Loc.Get("Coding.Review"));
            controls.Add(ask);
        }
        if (projects.Primary.Exists) controls.Add(ActionButton("Project files", async () =>
        {
            var fork = _fork;
            var editor = new ProjectEditor(Owner, () => selection.Open(scope, fork, Host.Workspace(_agentId).IsProtected));
            await editor.ShowDialog(Owner);
            await ReloadAsync();
        }));
        if (projects.Primary.Exists) controls.Add(ActionButton("Terminal", () =>
        {
            var current = selection.Get(scope, _fork).Primary;
            if (!current.Exists || current.Path != projects.Primary.Path || _shell.Agent.Id != _agentId ||
                scope != null && scope != _shell.Chat?.Id)
                throw new InvalidOperationException("The selected project changed. Refresh before opening the terminal.");
            new Terminal.TerminalWindow(current.Path).Show(Owner);
        }));
        if (_shell.Chat != null) controls.Add(ActionButton(_chatProject ? "Use agent scope" : "Use chat scope", async () =>
        {
            _chatProject = !_chatProject;
            _fork = null;
            await LoadAsync();
        }));
        if (_fork != null) controls.Add(ActionButton("Back to main project", async () =>
        {
            _fork = null;
            await LoadAsync();
        }));
        else controls.Add(ActionButton("Reset selection", async () =>
        {
            selection.Clear(scope);
            await ReloadAsync();
        }, "flat"));
        Add(Pair(Text("Coding projects", "title"), ActionButton("Refresh", () => ReloadAsync())),
            Card(Text(scope == null ? "Agent project" : "Project for " + _shell.Chat!.Name, "section"),
                Selectable(projects.Primary.Path, true), Row([.. controls]), enabled));
        if (projects.Projects.Count > 1 && _fork == null)
            Add(ListItems(projects.Projects.Skip(1).ToArray(), other => Pair(Text(other.Path),
                ActionButton("Select", async () =>
                {
                    selection.Select(other.Path, other.Label, scope);
                    await ReloadAsync();
                })), ""));
        if (!projects.Enabled) { Add(Text("Enable Git to inspect changes, manage branches and commit locally.")); return; }
        if (!projects.Primary.Exists) { Add(Text("This folder is unavailable.", "error")); return; }
        var view = Stack();
        Add(view);
        var git = selection.Open(scope, _fork);
        var status = await git.StatusAsync(Token);
        if (!status.IsRepository)
        {
            view.Children.Add(Card(Text("No Git repository in this folder."),
                ActionButton("Initialize repository", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Initialize Git?", git.Root, "Initialize")) return;
                    await git.InitializeAsync(Token);
                    await ReloadAsync();
                })));
            return;
        }

        view.Children.Add(Pair(Text(status.IsDetached ? "Detached HEAD" : status.Branch, "section"),
            Text(status.Upstream == null ? "Local" : $"{status.Upstream} · {status.Ahead} ahead · {status.Behind} behind")));
        var panels = Stack();
        void Switch(string tab)
        {
            _tab = tab;
            _ = _shell.GuardAsync(LoadAsync);
        }
        view.Children.Add(Row(new[] { "Changes", "History", "Branches", "Worktrees" }.Select(tab =>
            ActionButton(tab, () => Switch(tab), (_tab ?? "Changes") == tab ? "active" : "flat")).ToArray()));
        view.Children.Add(panels);
        switch (_tab)
        {
            case "History":
                var history = await git.HistoryAsync(100, Token);
                panels.Children.Add(ListItems(history, commit => Card(Text(commit.Message, "label"),
                    Pair(Text($"{commit.Hash[..8]} · {commit.Author} · {commit.Date.LocalDateTime:g}"),
                        ActionButton("Diff", async () => await ShowDiffAsync(commit.Hash[..8],
                            await git.CommitDiffAsync(commit.Hash, Token))))), "No commits yet."));
                break;
            case "Branches":
                var branches = await git.BranchesAsync(Token);
                panels.Children.Add(ActionButton("Create branch", async () =>
                {
                    var name = await _shell.Actions.AskAsync("Create and switch branch", "Branch name");
                    if (string.IsNullOrWhiteSpace(name)) return;
                    await git.CheckoutAsync(name.Trim(), create: true, Token);
                    await ReloadAsync();
                }, "primary"));
                panels.Children.Add(ListItems(branches, branch => Pair(Text(branch.Name, "label"),
                    branch.Current || branch.Remote ? Text(branch.Current ? "Current" : "Remote") :
                        ActionButton("Switch", async () =>
                        {
                            if (!await _shell.Actions.ConfirmAsync("Switch branch?", branch.Name, "Switch")) return;
                            await git.CheckoutAsync(branch.Name, cancellationToken: Token);
                            await ReloadAsync();
                        })), "No branches yet."));
                break;
            case "Worktrees":
                var origin = selection.Open(scope);
                panels.Children.Add(ActionButton("New worktree", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Create a worktree?",
                        "This creates a local branch and a separate working directory from HEAD.", "Create")) return;
                    _fork = await origin.ForkAsync(cancellationToken: Token);
                    _tab = "Changes";
                    await ReloadAsync();
                }, "primary"));
                panels.Children.Add(ListItems(await origin.ListForksAsync(Token), item => Card(Pair(
                    Stack(Text(item.Branch, "label"), Selectable(item.Path)), ActionButton("Open", async () =>
                    {
                        _fork = item;
                        _tab = "Changes";
                        await ReloadAsync();
                    }))), "No project worktrees."));
                break;
            default:
                var staged = status.Changes.Where(x => x.Staged).ToArray();
                if (staged.Length > 0) panels.Children.Add(ActionButton("Review and commit", async () =>
                {
                    var diff = await git.DiffAsync(staged: true, cancellationToken: Token);
                    var message = Entry(hint: "Describe this change", lines: 2);
                    if (!await WindowActions.DialogAsync(Owner, "Commit staged changes",
                        Stack(Field("Commit message", message), Selectable(diff, true)), "Commit")) return;
                    if (diff != await git.DiffAsync(staged: true, cancellationToken: Token))
                        throw new IOException("The staged changes have changed. Review them again.");
                    var result = await git.CommitAsync(Value(message), Token);
                    await ReloadAsync("Created local commit " + result.Hash[..8] + ".");
                }, "primary"));
                panels.Children.Add(ListItems(status.Changes, change =>
                {
                    var path = change.OriginalPath == null ? change.Path : change.OriginalPath + " → " + change.Path;
                    return Card(Pair(Stack(Text(path, "label"), Text((change.Staged ? "Staged" : "Unstaged") + " · " + change.Status)),
                        Row(ActionButton("Diff", async () => await ShowDiffAsync(change.Path,
                            await git.DiffAsync(change.Path, change.Staged, change.Status == "?", Token))),
                            ActionButton(change.Staged ? "Unstage" : "Stage", async () =>
                            {
                                if (change.Staged) await git.UnstageAsync([change.Path], Token);
                                else await git.StageAsync([change.Path], Token);
                                await ReloadAsync();
                            }))));
                }, "Working tree clean."));
                break;
        }
    }

    private Task ShowDiffAsync(string title, string diff)
    {
        Token.ThrowIfCancellationRequested();
        return WindowActions.DialogAsync(Owner, title, Selectable(diff.Length > 0 ? diff : "No text changes.", true), "Close");
    }
}
