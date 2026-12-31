using Avalonia.Controls;
using QwenPaw.Plugins;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Plugins()
    {
        var catalog = Host.Plugins;
        var list = Stack();
        Add(Card(Pair(Text("Local plugin folders", "section"), ActionButton("Refresh", () => ReloadAsync())),
            Selectable(catalog.PluginsDirectory, true),
            Text("Place each package in a separate folder with a plugin.json manifest. Only reviewed native tool workers can run."),
            ActionButton("Copy path", () => _shell.Actions.CopyAsync(catalog.PluginsDirectory))), list);
        _ = _shell.GuardAsync(async () =>
        {
            var discovery = await Task.Run(() => catalog.Discover(_agentId), Token);
            foreach (var issue in discovery.Issues) list.Children.Add(Text(issue.SourcePath + " · " + issue.Message, "error"));
            list.Children.Add(ListItems(discovery.Plugins, PluginCard, "No plugins found."));
        });
    }

    private Control PluginCard(PluginInfo plugin)
    {
        var catalog = Host.Plugins;
        var details = Stack(Text($"{plugin.Name} · {plugin.Version}", "section"), Text(plugin.Description),
            Text($"{plugin.Type} · {plugin.Author}"), Selectable(plugin.SourcePath, true));
        if (!plugin.Runnable)
        {
            details.Children.Add(Text(plugin.Reason ?? "This package requires another runtime."));
            return Card(details);
        }
        var buttons = Row();
        if (!plugin.Trusted) buttons.Children.Add(ActionButton("Review package", async () =>
        {
            var body = Stack(Text("This worker can run code with your account’s operating system permissions. " +
                "Only trust packages whose source you have verified."), Selectable(plugin.SourcePath, true),
                Text("Revision", "label"), Selectable(plugin.Revision, true), Text("Tools", "label"));
            foreach (var tool in plugin.Tools)
                body.Children.Add(Selectable($"{tool.Name} · {tool.Description}\n{tool.Schema}", true));
            if (plugin.Secrets.Count > 0) body.Children.Add(Text("Requested secrets · " + string.Join(", ", plugin.Secrets)));
            if (!await WindowActions.DialogAsync(Owner, "Trust this revision?", body, "Trust revision")) return;
            catalog.Trust(_agentId, plugin.Id, plugin.Revision);
            await ReloadAsync("Trusted this revision. Enable the plugin and grant individual tools.");
        }));
        else
        {
            buttons.Children.Add(ActionButton(plugin.Enabled ? "Disable" : "Enable", async () =>
            {
                catalog.SetEnabled(_agentId, plugin.Id, !plugin.Enabled);
                await ReloadAsync();
            }, plugin.Enabled ? "active" : null));
            buttons.Children.Add(ActionButton("Configure", async () =>
            {
                var config = await _shell.Actions.AskAsync("Plugin configuration", "JSON settings without secrets",
                    catalog.GetConfiguration(_agentId, plugin.Id), true);
                if (config == null) return;
                catalog.Configure(_agentId, plugin.Id, config);
                await ReloadAsync("Configuration saved.");
            }));
            buttons.Children.Add(ActionButton("Revoke trust", async () =>
            {
                catalog.RevokeTrust(_agentId, plugin.Id);
                await ReloadAsync();
            }, "danger"));
            if (plugin.Enabled)
                foreach (var tool in plugin.Tools)
                    details.Children.Add(Pair(Stack(Text(tool.Name, "label"), Text(tool.Description)),
                        ActionButton(tool.Enabled ? "Revoke" : "Grant", async () =>
                        {
                            catalog.SetToolEnabled(_agentId, plugin.Id, tool.Name, !tool.Enabled);
                            await ReloadAsync();
                        })));
        }
        details.Children.Add(buttons);
        return Card(details);
    }
}
