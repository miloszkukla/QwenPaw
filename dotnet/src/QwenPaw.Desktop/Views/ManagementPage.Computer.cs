using QwenPaw.ComputerUse;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void ComputerSettings()
    {
        if (!ComputerUseController.PlatformSupported)
        {
            Add(Card(Text("Computer use", "section"),
                Text("This integration requires the QwenPaw desktop helper on Windows or macOS. " +
                    "Computer control is unavailable on this system.")));
            return;
        }
        if (_shell.Computer is not { } current)
        {
            var executable = Entry(hint: "Absolute path to the helper");
            var digest = Entry(hint: "64 hexadecimal digits");
            Add(Card(Text("Computer use", "section"),
                Text("Connect a trusted local helper for this app session. Use the SHA-256 digest from a trusted release. " +
                    "QwenPaw checks it before starting the program. No OS permissions are granted here."),
                PathField("Computer-use helper", executable), Field("Trusted SHA-256", digest),
                Row(ActionButton("Enable for this session", async () =>
                {
                    _shell.ConfigureComputer(Value(executable), Value(digest));
                    await ReloadAsync("Select an agent before starting a task.");
                }))));
            return;
        }
        bool active = current.EnabledFor(_agentId);
        Add(Card(Text("Computer use", "section"),
            Selectable(current.HelperPath), Selectable(current.Sha256),
            Text("Tasks use only the selected model. You approve each action and application. " +
                "Only the task, final answer and model usage are saved. Access ends when the app closes."),
            Row(ActionButton("Disable for this session", async () =>
            {
                await _shell.DisableComputerAsync();
                await ReloadAsync("Computer use disabled.");
            }))),
            Card(Text(Agent.Name, "section"),
                Text(active ? "In Chat, choose Task mode → Use this computer. Switching agents clears this permission." :
                    "Allow this agent to request a desktop task. This permission never applies to normal chat or scheduled runs."),
                Row(ActionButton(active ? "Disable for this agent" : "Enable for this agent", async () =>
                {
                    _shell.EnableComputerForAgent(!active);
                    await ReloadAsync(active ? "Agent access disabled." : "Agent access enabled.");
                }))));
    }
}
