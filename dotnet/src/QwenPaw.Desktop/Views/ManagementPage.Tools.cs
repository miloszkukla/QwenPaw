using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private string _toolSearch = "";

    // The workspace saves a route, not a translated button caption.
    private string WorkspaceTabs(params string[] routes)
    {
        _tab ??= routes[0];
        Add(Row(routes.Select(route =>
        {
            var label = Loc.Get(route switch
            {
                "Tools" => "ToolCatalog.Title",
                "Files" => "Settings.Files",
                "Memory" => "ToolCatalog.GroupMemory",
                _ => "ToolCatalog." + route
            });
            var button = ActionButton(label, async () =>
            {
                _tab = route;
                await LoadAsync();
                _scroll.ScrollToHome();
            }, route == _tab ? "active" : "flat");
            if (route == "Tools")
            {
                AutomationProperties.SetAutomationId(button, "WorkspaceToolsTab");
                AutomationProperties.SetName(button, label);
            }
            return button;
        }).ToArray()));
        return _tab;
    }

    private sealed record ToolRow(CheckBox Toggle, TextBlock Gate, string Description, string SearchText);
    private sealed record ToolGroup(Border Card, List<ToolRow> Rows);

    private static string ToolDescription(ToolCatalogItem item)
    {
        var key = "ToolCatalogDescriptions." + item.Id;
        var translated = Loc.Get(key);
        return translated == key ? item.Description : translated;
    }

    private static string ToolDetails(ToolCatalogItem item)
    {
        var approval = Loc.Get(item.RequiresApproval ? "ToolCatalog.Approval" : "ToolCatalog.ActionChecks");
        var gate = item.Availability == ToolAvailability.Ready && !item.Enabled
            ? "ReadyIfEnabled" : item.Availability.ToString();
        return approval + " · " + Loc.Get("ToolCatalog.Gate" + gate);
    }

    private void ToolPreferences()
    {
        var catalog = Host.ToolCatalog(_agentId);
        var search = Entry(_toolSearch, Loc.Get("ToolCatalog.Hint"));
        var enable = new Button { Content = Loc.Get("ToolCatalog.EnableAll"), Classes = { "primary" } };
        var disable = new Button { Content = Loc.Get("ToolCatalog.DisableAll") };
        var summary = Text("", "label");
        var status = Text("");
        status.IsVisible = false;
        var off = Text(Loc.Get("ToolCatalog.GateToolsOff"), "label");
        var empty = Text(Loc.Get("ToolCatalog.Empty"));
        var panel = Stack(Card(Text(Loc.Format("ToolCatalog.Heading", Agent.Name), "section"),
            Text(Loc.Get("ToolCatalog.Scope")), off, Field(Loc.Get("ToolCatalog.Search"), search),
            Row(enable, disable), summary, status), empty);
        AutomationProperties.SetAutomationId(search, "ToolCatalogSearch");
        AutomationProperties.SetAutomationId(summary, "ToolCatalogSummary");
        AutomationProperties.SetAutomationId(status, "ToolCatalogStatus");
        AutomationProperties.SetAutomationId(empty, "ToolCatalogEmpty");
        AutomationProperties.SetLiveSetting(summary, AutomationLiveSetting.Polite);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(enable, "ToolCatalogEnableAll");
        AutomationProperties.SetAutomationId(disable, "ToolCatalogDisableAll");
        AutomationProperties.SetName(enable, Loc.Get("ToolCatalog.EnableAll"));
        AutomationProperties.SetName(disable, Loc.Get("ToolCatalog.DisableAll"));
        AutomationProperties.SetHelpText(enable, Loc.Get("ToolCatalog.Scope"));
        AutomationProperties.SetHelpText(disable, Loc.Get("ToolCatalog.Scope"));

        var rows = new Dictionary<string, ToolRow>(StringComparer.Ordinal);
        var groups = new List<ToolGroup>();
        bool updating = false;

        bool Current() => !_page.IsCancellationRequested && _shell.Page == "Workspace" && _tab == "Tools" &&
            _shell.Agent.Id == _agentId && catalog.AgentId == _agentId && _content.Children.Contains(panel);

        void Filter()
        {
            string query = Value(search);
            int shown = 0;
            foreach (var group in groups)
            {
                int matches = 0;
                foreach (var row in group.Rows)
                {
                    row.Toggle.IsVisible = row.SearchText.Contains(query, StringComparison.OrdinalIgnoreCase);
                    if (row.Toggle.IsVisible) matches++;
                }
                group.Card.IsVisible = matches != 0;
                shown += matches;
            }
            empty.IsVisible = shown == 0;
            summary.Text = Loc.Format("ToolCatalog.Summary", catalog.Tools.Count(t => t.Enabled), rows.Count, shown);
        }

        void Sync()
        {
            off.IsVisible = !catalog.ToolsEnabled;
            foreach (var item in catalog.Tools)
            {
                var row = rows[item.Id];
                row.Toggle.IsChecked = item.Enabled;
                var detail = ToolDetails(item);
                row.Gate.Text = detail;
                AutomationProperties.SetHelpText(row.Toggle, row.Description + " " + detail);
                AutomationProperties.SetItemStatus(row.Toggle, detail);
            }
            Filter();
        }

        void Notice(string key, bool error)
        {
            status.Classes.Set("muted", !error);
            status.Classes.Set("error", error);
            status.Text = Loc.Get("ToolCatalog." + key);
            status.IsVisible = true;
        }

        void Change(bool enabled, string? id = null)
        {
            if (updating || !panel.IsEnabled || !Current()) return;
            updating = true;
            try
            {
                if (Host.CurrentAgent.Id != _agentId)
                {
                    Sync();
                    panel.IsEnabled = false;
                    Notice("AgentChanged", true);
                    return;
                }
                ToolCatalogSnapshot updated;
                try
                {
                    updated = Host.ChangeTools(catalog, enabled, id);
                    Notice("Saved", false);
                }
                catch (InvalidOperationException)
                {
                    updated = Host.ToolCatalog(_agentId);
                    Notice("Conflict", true);
                }
                if (!Current()) return;
                if (updated.AgentId != _agentId || updated.Tools.Count != rows.Count ||
                    updated.Tools.Any(item => !rows.ContainsKey(item.Id))) throw new InvalidDataException();
                catalog = updated;
                Sync();
                _shell.Refresh();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                if (!Current()) return;
                // Keep the last confirmed preferences visible until the owner refreshes the workspace.
                Sync();
                panel.IsEnabled = false;
                Notice(ex is KeyNotFoundException ? "AgentChanged" : "Failed", true);
            }
            finally { updating = false; }
        }

        foreach (var section in catalog.Tools.GroupBy(item => item.Group))
        {
            var name = Loc.Get("ToolCatalog.Group" + section.Key);
            var contents = Stack(Text(name, "section"));
            var group = new ToolGroup(Card(contents), []);
            AutomationProperties.SetAutomationId(group.Card, "ToolCatalogGroup." + section.Key);
            AutomationProperties.SetName(group.Card, name);
            foreach (var item in section)
            {
                var description = ToolDescription(item);
                var text = Text(description);
                var gate = Text("", "label");
                var details = Stack(Text(item.Id, "section"), text, gate);
                details.Spacing = 3;
                var toggle = new CheckBox
                {
                    Content = details,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    IsChecked = item.Enabled
                };
                AutomationProperties.SetAutomationId(toggle, "ToolCatalogToggle." + item.Id);
                AutomationProperties.SetName(toggle, Loc.Format("ToolCatalog.Preference", item.Id));
                AutomationProperties.SetAutomationId(text, "ToolCatalogDescription." + item.Id);
                AutomationProperties.SetAutomationId(gate, "ToolCatalogGate." + item.Id);
                var row = new ToolRow(toggle, gate, description, $"{item.Id}\n{description}\n{item.Description}\n{name}\n{section.Key}");
                rows.Add(item.Id, row);
                group.Rows.Add(row);
                contents.Children.Add(toggle);
                toggle.IsCheckedChanged += (_, _) => Change(toggle.IsChecked == true, item.Id);
            }
            groups.Add(group);
            panel.Children.Add(group.Card);
        }

        Add(panel);
        Sync();
        search.PropertyChanged += (_, change) =>
        {
            if (change.Property != TextBox.TextProperty || !Current()) return;
            _toolSearch = search.Text ?? "";
            Filter();
        };
        enable.Click += (_, _) => Change(true);
        disable.Click += (_, _) => Change(false);
    }
}
