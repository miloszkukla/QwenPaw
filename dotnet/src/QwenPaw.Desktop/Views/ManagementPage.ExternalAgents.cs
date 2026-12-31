using Avalonia.Controls;
using QwenPaw.Acp;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void AcpRunners()
    {
        var settings = Host.Runners(_agentId);
        var active = Host.ConnectedRunners(_agentId);
        Add(Text("External agents", "section"),
            Text("Connect trusted programs that speak Agent Client Protocol over standard input and output. " +
                "Saving a runner does not launch it. Each delegation and permission response needs your approval."));
        if (active.Count > 0)
        {
            Add(Card(Pair(Stack(Text("Connected for this session", "label"), Text(string.Join(", ", active))),
                ActionButton("Disconnect ACP", async () =>
                {
                    await Host.DisconnectRunnersAsync(_agentId);
                    await ReloadAsync("External agent processes stopped.");
                })), Text("Disconnect before changing the runner list.")));
        }
        else
        {
            var commands = Row(ActionButton("Add runner", () => EditRunnerAsync(settings, null), "primary"));
            if (settings.Runners.Count > 0)
                commands.Children.Add(ActionButton("Connect runners", () => ConnectRunnersAsync(settings)));
            Add(commands);
        }
        Add(ListItems(settings.Runners, runner =>
        {
            var buttons = Row();
            if (active.Count == 0)
            {
                buttons.Children.Add(ActionButton("Edit", () => EditRunnerAsync(settings, runner)));
                buttons.Children.Add(ActionButton("Remove", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Remove runner", $"Remove {runner.Name} from this agent?", "Remove")) return;
                    Host.SaveRunners(_agentId, settings.Revision, settings.Runners.Where(r => r.Name != runner.Name).ToArray());
                    await ReloadAsync("Runner removed.");
                }));
            }
            return Card(Pair(Text(runner.Name, "label"), buttons), RunnerDescription(runner));
        }, "No ACP runners registered."));
    }

    private static Control RunnerDescription(AcpRunner runner)
    {
        var launch = runner.Launch;
        return Selectable($"{launch.Executable}\nWorking directory · {launch.WorkingDirectory}\n" +
            $"Arguments · {System.Text.Json.JsonSerializer.Serialize(launch.Arguments ?? [])}\n" +
            $"Environment · {string.Join(", ", launch.EnvironmentVariables ?? [])}\n" +
            $"Time limit · {runner.MaxRuntimeSeconds} seconds");
    }

    private async Task ConnectRunnersAsync(RunnerSettings settings)
    {
        var choices = settings.Runners.Select(r => (Runner: r, Check: Toggle(r.Name, false))).ToArray();
        var body = Stack(Text("Choose the exact programs this agent can request until you disconnect or exit. " +
            "They run with your operating system permissions and may use their own files, network and saved credentials."));
        foreach (var item in choices) body.Children.Add(Card(item.Check, RunnerDescription(item.Runner)));
        if (!await WindowActions.DialogAsync(Owner, "Trust ACP runners", body, "Connect", validate: () =>
        {
            var selected = choices.Where(i => i.Check.IsChecked == true).Select(i => i.Runner.Name).ToArray();
            if (selected.Length == 0) throw new ArgumentException("Select at least one trusted runner.");
            Host.ConnectRunners(_agentId, settings.Revision, selected);
        }, token: Token)) return;
        await ReloadAsync("Selected runners available in local chats with tools enabled.");
    }

    private async Task EditRunnerAsync(RunnerSettings settings, AcpRunner? prior)
    {
        var name = Entry(prior?.Name, "reviewer");
        var executable = Entry(prior?.Launch.Executable, "Absolute executable path");
        var directory = Entry(prior?.Launch.WorkingDirectory ?? Host.Workspace(_agentId).Root);
        var arguments = Entry(string.Join("\n", prior?.Launch.Arguments ?? []), "One argument per line", lines: 3);
        var variables = Entry(string.Join(", ", prior?.Launch.EnvironmentVariables ?? []), "Optional variable names");
        var timeout = Entry((prior?.MaxRuntimeSeconds ?? 300).ToString());
        var body = Stack(Text("Use a trusted executable and a dedicated folder. Avoid secrets in arguments. " +
            "Only save the names of environment variables you intend to share."),
            Columns(Field("Runner name", name), Field("Timeout (seconds)", timeout)),
            PathField("ACP executable", executable), Field("Working directory", directory),
            Field("Arguments", arguments), Field("Additional environment variables", variables));
        if (!await WindowActions.DialogAsync(Owner, prior == null ? "Add ACP runner" : "Edit ACP runner", body, "Save runner",
            validate: () =>
            {
                var lines = arguments.Text?.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries) ?? [];
                var launch = new AcpLaunch(Value(executable), Value(directory), lines, Values(variables));
                var runner = new AcpRunner(Value(name), launch, int.Parse(Value(timeout)));
                Host.SaveRunners(_agentId, settings.Revision, [.. settings.Runners.Where(r => r.Name != prior?.Name), runner]);
            }, token: Token)) return;
        await ReloadAsync("ACP runner saved. Connect it separately.");
    }
}
