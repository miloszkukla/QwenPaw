using System.Globalization;
using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.RemoteMemory;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private Control RemoteMemoryBackendCard(RemoteMemoryProfile profile)
    {
        var settings = profile.Options;
        var state = Text($"{profile.Label} · {new Uri(settings.BaseUrl).GetLeftPart(UriPartial.Authority)} · " +
            $"Recall {(settings.AutoRecall ? "on" : "off")} · Save {(settings.AutoPersist ? "on" : "off")}");
        var status = Text(Host.RemoteMemoryError(_agentId) ?? (settings.Backend == RemoteMemoryBackend.Adbpg
            ? "Test sends a fixed search phrase to ADBPG." : "Test checks your OpenViking tenant identity."));
        return Card(Text("Chat memory", "section"), state,
            Row(ActionButton("Edit " + profile.Label, () => EditRemoteMemoryAsync(settings.Backend, profile)),
                ActionButton("Test service", async () =>
                {
                    status.Text = "Checking the saved service…";
                    try { status.Text = "Connected · Scope " + await Host.ProbeRemoteMemoryAsync(_agentId, Token); }
                    catch { status.Text = "Connection check failed."; throw; }
                }),
                ActionButton("Use local memory", async () =>
                {
                    Host.SaveRemoteMemory(_agentId, null);
                    await ReloadAsync($"{profile.Label} disconnected. Existing remote memories are unchanged.");
                })),
            Text("Only local chats with full tool access use the service. Manual note actions below still use your files."),
            status);
    }

    private async Task EditRemoteMemoryAsync(RemoteMemoryBackend backend, RemoteMemoryProfile? profile = null)
    {
        bool viking = backend == RemoteMemoryBackend.OpenViking;
        var label = viking ? "OpenViking" : "ADBPG";
        var current = profile?.Options ?? new RemoteMemoryOptions(backend, "");
        var url = Entry(current.BaseUrl, "https://");
        var variable = Entry(profile?.KeyVariable, viking ? "OPENVIKING_API_KEY" : "ADBPG_API_KEY");
        var timeout = Entry(current.Timeout.ToString(CultureInfo.InvariantCulture));
        var results = Entry(current.MaxResults.ToString());
        var bytes = Entry(current.MaxContextBytes.ToString());
        var tokens = Entry(current.RetrievalTokenBudget.ToString());
        var commits = Toggle("Commit after every saved turn", current.CommitPolicy == OpenVikingCommitPolicy.EveryTurn);
        var isolation = Toggle("Isolate this agent’s memories", current.MemoryIsolation);
        var retrieve = Toggle("Send my prompts for automatic recall", current.AutoRecall);
        var persist = Toggle(viking ? "Save prompts and answers automatically" : "Save prompts automatically", current.AutoPersist);
        void ResetConsent(object? _, EventArgs __)
        {
            retrieve.IsChecked = false;
            persist.IsChecked = false;
        }
        url.TextChanging += ResetConsent;
        variable.TextChanging += ResetConsent;
        isolation.IsCheckedChanged += ResetConsent;
        var body = Stack(Text("Choose a trusted server. The model must ask before searching it. " +
                "Automatic recall and saving send chat text without a separate approval each time."),
            Field(label + " server URL", url), Field("API key environment variable", variable),
            Columns(Field("Timeout (s)", timeout), Field("Search results", results)),
            viking ? Columns(Field("Context budget (bytes)", bytes), Field("Retrieval tokens", tokens))
                : Field("Context budget (bytes)", bytes),
            isolation, Text(viking
                ? "Use a separate tenant user for each agent and installation. Search covers all memories for that user."
                : "Isolation uses this installation’s identity. Turning it off can let other installations share memories."),
            retrieve, persist);
        if (viking) body.Children.Add(commits);
        if (!await WindowActions.DialogAsync(Owner, label, body, "Save connection", validate: () =>
        {
            var options = new RemoteMemoryOptions(backend, Value(url), double.Parse(Value(timeout), CultureInfo.InvariantCulture),
                retrieve.IsChecked == true, persist.IsChecked == true, int.Parse(Value(results)), int.Parse(Value(bytes)),
                isolation.IsChecked == true, int.Parse(Value(tokens)), commits.IsChecked == true
                    ? OpenVikingCommitPolicy.EveryTurn : OpenVikingCommitPolicy.Auto);
            Host.SaveRemoteMemory(_agentId, new(options, Value(variable)));
        })) return;
        await ReloadAsync("Chat memory settings saved.");
    }
}
