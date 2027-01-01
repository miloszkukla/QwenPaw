using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Host;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task OpenToolCatalogAsync(MainWindow window)
    {
        bool Has(string id) => window.GetVisualDescendants().OfType<Control>()
            .Any(c => AutomationProperties.GetAutomationId(c) == id);
        window.Model.Navigate("Workspace");
        await UntilAsync(() => Has("WorkspaceToolsTab"));
        Element<Button>(window, "WorkspaceToolsTab").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Has("ToolCatalogDescription.read_file"));
        Assert.Equal("Workspace", window.Model.Page);
    }

    [AvaloniaFact]
    public async Task ToolCatalogSearchAndBulkChangesIncludeHiddenToolsForOneAgentOnly()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var agent = host.CurrentAgent with { DisabledTools = ["future-extension"] };
            host.Store.SaveAgent(agent);
            host.Store.CreateAgent(agent with { Id = "other", Name = "Another agent" });
            window.Model.Refresh();
            await OpenToolCatalogAsync(window);
            var search = Element<TextBox>(window, "ToolCatalogSearch");
            var read = Element<CheckBox>(window, "ToolCatalogToggle.read_file");
            var shell = Element<CheckBox>(window, "ToolCatalogToggle.execute_shell_command");
            var shellGate = Element<TextBlock>(window, "ToolCatalogGate.execute_shell_command");
            Assert.Contains(Loc.Get("ToolCatalog.Approval"), shellGate.Text);
            Assert.Contains(Loc.Get("ToolCatalog.GateShell"), shellGate.Text);
            Assert.Equal(Loc.Format("ToolCatalog.Preference", "read_file"), AutomationProperties.GetName(read));
            Assert.Contains(Loc.Get("ToolCatalogDescriptions.read_file"), AutomationProperties.GetHelpText(read));
            Assert.True(read.IsChecked);
            search.Text = "READ_FILE";
            await UntilAsync(() => !shell.IsVisible);
            Assert.True(read.IsEffectivelyVisible);
            Assert.False(Element<Border>(window, "ToolCatalogGroup.Agents").IsVisible);
            Assert.True(read.Focus());
            read.IsChecked = false;
            Assert.True(read.IsFocused);
            Assert.Equal("READ_FILE", search.Text);
            Assert.Contains("read_file", window.Model.Agent.DisabledTools ?? []);
            Assert.DoesNotContain(host.SelectableTools(agent.Id), t => t.Name == "read_file");
            await DrawAsync(window, "tool-catalog-filtered");
            Element<Button>(window, "ToolCatalogDisableAll").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(shell.IsChecked);
            Assert.All(host.ToolCatalog(agent.Id).Tools, t => Assert.False(t.Enabled));
            Element<Button>(window, "ToolCatalogEnableAll").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(read.IsChecked);
            Assert.True(shell.IsChecked);
            Assert.Contains(Loc.Get("ToolCatalog.GateShell"), shellGate.Text);
            Assert.Equal(["future-extension"], host.Agent(agent.Id).DisabledTools ?? []);
            Assert.Equal(["future-extension"], host.Agent("other").DisabledTools ?? []);
            Assert.Equal("READ_FILE", search.Text);
            search.Text = "nonexistent tool for test";
            await UntilAsync(() => Element<TextBlock>(window, "ToolCatalogEmpty").IsVisible);
            search.Text = "";
            await UntilAsync(() => shell.IsVisible);
            await DrawAsync(window, "tool-catalog");
        });
    }

    [AvaloniaFact]
    public async Task ToolCatalogRejectsStaleWindowsAndDetachedControls()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var agent = host.CurrentAgent;
            host.Store.CreateAgent(agent with { Id = "second" });
            await OpenToolCatalogAsync(window);
            var read = Element<CheckBox>(window, "ToolCatalogToggle.read_file");
            var write = Element<CheckBox>(window, "ToolCatalogToggle.write_file");
            var status = Element<TextBlock>(window, "ToolCatalogStatus");
            using var concurrent = new PawStore(host.Root);
            concurrent.UpdateDisabledTools(agent, ["write_file"]);
            read.IsChecked = false;
            Assert.True(read.IsChecked);
            Assert.False(write.IsChecked);
            Assert.Equal(Loc.Get("ToolCatalog.Conflict"), status.Text);
            Assert.Equal(["write_file"], host.Agent(agent.Id).DisabledTools ?? []);
            host.SelectAgent("second");
            read.IsChecked = false;
            Assert.Equal(Loc.Get("ToolCatalog.AgentChanged"), status.Text);
            Assert.Equal(["write_file"], host.Agent(agent.Id).DisabledTools ?? []);
            Assert.Null(host.Agent("second").DisabledTools);
            window.Model.Navigate("Chat");
            host.SelectAgent(agent.Id);
            write.IsChecked = true;
            Assert.Equal(["write_file"], host.Agent(agent.Id).DisabledTools ?? []);
        });
    }

    [AvaloniaFact]
    public async Task ToolCatalogLocalizedDescriptionsAndGatesCoverEveryNativeTool()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                var catalog = host.ToolCatalog(host.CurrentAgent.Id);
                foreach (var language in Loc.Languages)
                {
                    app.SetLanguage(language.Code);
                    window.Model.Refresh();
                    await OpenToolCatalogAsync(window);
                    var labels = window.GetVisualDescendants().OfType<TextBlock>()
                        .Where(t => AutomationProperties.GetAutomationId(t)?.StartsWith("ToolCatalogDescription.", StringComparison.Ordinal) == true)
                        .ToDictionary(t => AutomationProperties.GetAutomationId(t)!);
                    Assert.Equal(catalog.Tools.Count, labels.Count);
                    foreach (var item in catalog.Tools)
                    {
                        var key = "ToolCatalogDescriptions." + item.Id;
                        Assert.NotEqual(key, Loc.Get(key));
                        Assert.Equal(Loc.Get(key), labels["ToolCatalogDescription." + item.Id].Text);
                    }
                    foreach (var availability in Enum.GetValues<ToolAvailability>())
                    {
                        var key = "ToolCatalog.Gate" + availability;
                        Assert.NotEqual(key, Loc.Get(key));
                    }
                    Assert.Equal(Loc.Get("ToolCatalog.Title"), Element<Button>(window, "WorkspaceToolsTab").Content);
                    var search = Element<TextBox>(window, "ToolCatalogSearch");
                    Assert.Equal(Loc.Get("ToolCatalog.Hint"), search.PlaceholderText);
                    search.Text = Loc.Get("ToolCatalogDescriptions.read_file");
                    await UntilAsync(() => !Element<CheckBox>(window, "ToolCatalogToggle.list_files").IsVisible);
                    Assert.True(Element<CheckBox>(window, "ToolCatalogToggle.read_file").IsVisible);
                    if (language.Code is "ru" or "zh")
                        await DrawAsync(window, "tool-catalog-" + language.Code);
                    window.Model.Navigate("Chat");
                }
            });
        }
        finally { app.SetLanguage(original); }
    }
}
