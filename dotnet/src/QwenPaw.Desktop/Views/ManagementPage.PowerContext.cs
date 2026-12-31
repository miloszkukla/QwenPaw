using System.Globalization;
using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.PowerContext;
using QwenPaw.RemoteMemory;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private Control MemoryBackend(PowerContextProfile? profile)
    {
        var settings = profile?.Options;
        var state = Text(settings == null ? "Local Markdown · Search and capture use this agent’s files."
            : $"PowerContext · {new Uri(settings.BaseUrl).GetLeftPart(UriPartial.Authority)} · " +
              $"Recall {(settings.AutoRecall ? "on" : "off")} · Save {(settings.AutoPersist ? "on" : "off")}");
        var actions = Row(ActionButton(settings == null ? "Connect PowerContext" : "Edit PowerContext",
            () => ConfigurePowerContextAsync(profile)));
        var content = Stack(Text("Chat memory", "section"), state, actions);
        if (settings == null)
        {
            actions.Children.Add(ActionButton("Connect ADBPG", () => EditRemoteMemoryAsync(RemoteMemoryBackend.Adbpg)));
            actions.Children.Add(ActionButton("Connect OpenViking", () => EditRemoteMemoryAsync(RemoteMemoryBackend.OpenViking)));
        }
        if (settings != null)
        {
            content.Children.Add(Text("Only local chats with full tool access use the service. Manual note actions below still use your files."));
            var status = Text(Host.PowerContextError(_agentId) ?? "Test sends a fixed search phrase to the saved server.");
            content.Children.Add(status);
            actions.Children.Add(ActionButton("Test service", async () =>
            {
                status.Text = "Checking the saved service…";
                try { status.Text = "Connected · Scope " + await Host.ProbePowerContextAsync(_agentId, Token); }
                catch { status.Text = "Connection check failed."; throw; }
            }));
            actions.Children.Add(ActionButton("Use local memory", async () =>
            {
                Host.SavePowerContext(_agentId, null);
                await ReloadAsync("PowerContext disconnected. Existing remote memories are unchanged.");
            }));
        }
        return Card(content);
    }

    private async Task ConfigurePowerContextAsync(PowerContextProfile? profile)
    {
        var current = profile?.Options ?? new PowerContextOptions("http://127.0.0.1:8000");
        var url = Entry(current.BaseUrl);
        var variable = Entry(profile?.KeyVariable, "Optional variable name");
        var scope = Entry(current.ScopeId, "Isolate this agent on this installation");
        var timeout = Entry(current.Timeout.ToString(CultureInfo.InvariantCulture));
        var results = Entry(current.MaxResults.ToString());
        var bytes = Entry(current.MaxContextBytes.ToString());
        var retrieve = Toggle("Send my prompts for automatic recall", current.AutoRecall);
        var persist = Toggle("Save each completed turn automatically", current.AutoPersist);
        void ResetConsent(object? _, EventArgs __)
        {
            retrieve.IsChecked = false;
            persist.IsChecked = false;
        }
        url.TextChanging += ResetConsent;
        scope.TextChanging += ResetConsent;
        variable.TextChanging += ResetConsent;
        var body = Stack(Text("Connect a trusted server. The model must ask before using search or save tools. " +
                "Automatic recall and saving send chat text without a separate approval each time."),
            Field("PowerContext server URL", url), Field("Bearer token environment variable", variable),
            Field("Memory scope", scope), Text("A shared scope lets other agents on the same server read these memories."),
            Columns(Field("Timeout (s)", timeout), Field("Search results", results)), Field("Context budget (bytes)", bytes),
            retrieve, persist);
        if (!await WindowActions.DialogAsync(Owner, "PowerContext", body, "Save connection", validate: () =>
        {
            var options = new PowerContextOptions(Value(url), Value(scope),
                double.Parse(Value(timeout), CultureInfo.InvariantCulture), retrieve.IsChecked == true,
                persist.IsChecked == true, int.Parse(Value(results)), int.Parse(Value(bytes)));
            Host.SavePowerContext(_agentId, new(options, Optional(variable)));
        })) return;
        await ReloadAsync("Chat memory settings saved.");
    }
}
