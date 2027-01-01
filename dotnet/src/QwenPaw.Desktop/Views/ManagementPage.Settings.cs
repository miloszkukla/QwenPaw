using Avalonia.Controls;
using QwenPaw.Portability;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Settings()
    {
        Add(Text("Preferences", "title"));
        var theme = Select(["System", "Light", "Dark"], Host.Store.Setting("theme") ?? "System");
        theme.SelectionChanged += (_, _) =>
        {
            if (theme.SelectedItem is not string value) return;
            _shell.Guard(() =>
            {
                Host.Store.SetSetting("theme", value);
                App.SetTheme(value);
            });
        };
        var modifier = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
        var interactive = Toggle("Enable interactive answers for " + Agent.Name, _shell.InteractiveAnswers);
        interactive.IsCheckedChanged += (_, _) => _shell.Guard(() =>
        {
            Host.Store.SetSetting("openui:" + _agentId, interactive.IsChecked == true ? "1" : null);
            _shell.Refresh();
        });
        var offload = Toggle("Move slow tools to the background automatically", Host.Offloads.Automatic(_agentId));
        offload.IsCheckedChanged += (_, _) => _shell.Guard(() => Host.Offloads.SetAutomatic(_agentId, offload.IsChecked == true));
        Add(Card(Text("Appearance", "section"), Field("Color theme", theme),
            Text($"{modifier}+N   New chat      {modifier}+K   Search      {modifier}+B   Sidebar      {modifier}+,   Settings")),
            PetSettings(),
            Card(Pair(Stack(Text("Active agent", "section"), Text(Agent.Name + " · " + Agent.Id)),
                ActionButton("Manage agents", () => _shell.Navigate("Agents"))),
                Pair(Stack(Text("Default provider", "label"), Text(Host.Provider(Agent.ProviderId).Name)),
                    ActionButton("Manage models", () => _shell.Navigate("Models")))),
            Card(Text("Interactive answers", "section"), interactive,
                Text("Allow charts and forms in local chats. Controls work locally. Buttons can prepare a draft for you to review. " +
                    "This adds formatting instructions to the model prompt. Never enter secrets in a generated form.")),
            Card(Text("Tool offload · " + Agent.Name, "section"), offload,
                Text("After half the timeout, approved shell, web and MCP calls can continue in Inbox → Tasks. " +
                    "You can also move one yourself during chat. Closing this app stops its unfinished tasks.")),
            Card(Pair(Text("Token usage · " + Agent.Name, "section"), ActionButton("View report", UsageReportAsync)),
                ListItems(Host.Store.Usage(_agentId), usage =>
                    Stack(Text($"{usage.ProviderId} · {usage.Model}  ·  {usage.Runs:N0} runs", "label"),
                        Text($"{usage.InputTokens:N0} input    {usage.OutputTokens:N0} output    {usage.CachedTokens:N0} cached")),
                    "No recorded runs for this agent.")),
            Card(Pair(Text("Local profile", "section"), ActionButton("Run local checks", LocalChecksAsync)),
                Selectable(Host.Root, true),
                Text("A backup contains private conversations, documents and settings. Store it in a safe location."),
                Row(ActionButton("Export profile", () => ExportProfileAsync(false)),
                    ActionButton("Export selected agents", () => ExportProfileAsync(true)),
                    ActionButton("Verify backup", () => ArchiveAsync(false)),
                    ActionButton("Restore to new profile", () => ArchiveAsync(true))),
                Row(ActionButton("Import a QwenPaw workspace", ImportAsync),
                    ActionButton("Import Codex or Qoder", ReviewAgentSourceAsync),
                    ActionButton("Imported drafts", ShowImportedDraftsAsync))));
    }

    private async Task UsageReportAsync()
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var from = Entry(today.AddDays(-29).ToString("yyyy-MM-dd"));
        var through = Entry(today.ToString("yyyy-MM-dd"));
        var chat = Toggle("Only the selected conversation", false);
        chat.IsEnabled = _shell.Chat != null;
        if (!await WindowActions.DialogAsync(Owner, "Usage report", Stack(Text("Choose local dates in YYYY-MM-DD format."),
            Columns(Field("From", from), Field("Through", through)), chat), "View report")) return;
        DateOnly Day(TextBox field) => DateOnly.ParseExact(Value(field), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var filter = new Storage.UsageFilter(_agentId, chat.IsChecked == true ? _shell.Chat?.Id : null,
            Day(from), Day(through), TimeZone: TimeZoneInfo.Local);
        var report = await Task.Run(() => Host.Store.UsageReport(filter), Token);
        if (Token.IsCancellationRequested) return;
        var body = Stack(Text($"{report.TotalTokens:N0} tokens · {report.Runs:N0} runs", "section"),
            Text($"{report.InputTokens:N0} input · {report.OutputTokens:N0} output · {report.CachedTokens:N0} cached"),
            ListItems(report.Rows, r => Card(Text($"{r.ProviderId} · {r.Model}", "label"),
                Text($"{r.Purpose} · {r.TotalTokens:N0} tokens · {r.Runs:N0} runs")), "No usage for these dates."),
            new Expander
            {
                Header = "Daily breakdown", Content = ListItems(report.Daily,
                    d => Text($"{d.Date:yyyy-MM-dd} · {d.Model} · {d.Purpose} · {d.TotalTokens:N0} tokens"), "No activity.")
            });
        if (await WindowActions.DialogAsync(Owner, "Token usage", body, "Save JSON"))
            await _shell.Actions.SaveAsync("usage.json", System.Text.Json.JsonSerializer.Serialize(report, QwenPaw.Host.PawHost.Json));
    }

    private async Task ImportAsync()
    {
        if (await FolderAsync("Select a QwenPaw data folder or workspace") is not { } source) return;
        var plan = await Task.Run(() => UpstreamMigration.Preview(source, Token), Token);
        Token.ThrowIfCancellationRequested();
        var body = Stack(Text("Review what will be copied to a new profile. Your source folder stays unchanged."),
            Text($"{plan.KanbanCards} cards · {plan.Missions} missions · {plan.CreatorProjects} Creator projects · " +
                $"{plan.ScrollSettings} with Scroll settings"),
            ListItems(plan.Agents, agent => Card(Text(agent.Name, "section"),
                Text($"{agent.Chats} chats · {agent.Messages} messages · {agent.Documents} documents · " +
                    $"{agent.Skills} skills · {agent.Jobs} schedules"),
                Text(ScrollPreview(agent.Scroll)),
                new Expander { Header = "Files", Content = Selectable(string.Join("\n", agent.Files), true) }),
                "No agents to import."), Text(string.Join("\n", plan.Warnings)));
        if (!await WindowActions.DialogAsync(Owner, "Review import", body, "Choose destination")) return;
        if (await FreshProfileAsync("Imported-QwenPaw") is not { } target) return;
        await Task.Run(() => UpstreamMigration.Apply(source, target, plan.Fingerprint, Token), Token);
        await ProfileReadyAsync(target);
    }

    internal static string ScrollPreview(MigrationScroll? scroll)
    {
        if (scroll == null) return "Scroll will use the default settings.";
        var days = scroll.HistoryRetentionDays switch
        {
            0 => "unlimited recall",
            1 => "1 day of recall",
            var n => $"{n} days of recall"
        };
        var summary = scroll.GenerateSummaries ? $"summaries on, {scroll.SummaryTimeoutSeconds} s timeout" : "summaries off";
        return $"Scroll {(scroll.Enabled ? "on" : "off")} · {scroll.Source} · " +
            $"trigger {scroll.TriggerRatio * 100:G6}% · reserve {scroll.ReserveRatio * 100:G6}% · {days} · " +
            $"{summary} · tool preview {scroll.ToolPreviewBytes:N0} bytes";
    }

    private static Control ReportView(ArchiveReport report)
    {
        var summary = Stack(Text($"{report.Agents} agents · {report.Chats} chats · {report.Jobs} schedules · " +
            $"{report.Checkpoints} checkpoints"), Text($"{report.CreatorProjects} projects · {report.DataSets} datasets · " +
            $"{report.AnalysisResults} saved results · {report.Loops} loops · {report.KanbanCards} cards"),
            Text($"{report.FileCount:N0} files · {report.Bytes:N0} bytes"),
            Text("Archive SHA-256", "label"), Selectable(report.Sha256, true));
        if (report.Excluded.Count != 0)
            summary.Children.Add(Text("Excluded files and folders\n" + string.Join("\n", report.Excluded)));
        return summary;
    }

    private async Task ExportProfileAsync(bool selective)
    {
        string[]? ids = null;
        if (selective)
        {
            var agents = Host.Store.Agents();
            var items = agents.Select(agent => Toggle(agent.Name + " · " + agent.Id, agent.Id == _agentId)).ToArray();
            var form = Stack(Text("The export includes each selected agent’s private conversations and files. " +
                "It omits shared inbox history and global integrations."), Stack(items));
            if (!await WindowActions.DialogAsync(Owner, "Export selected agents", form, "Choose file")) return;
            ids = agents.Where((_, index) => items[index].IsChecked == true).Select(a => a.Id).ToArray();
            if (ids.Length == 0) throw new ArgumentException("Choose at least one agent.");
        }
        var target = await SavePathAsync("Export to a new file", $"QwenPaw-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        if (target == null) return;
        var report = await Task.Run(() => ids == null ? ProfileArchive.Export(Host.Root, target, Token) :
            ProfileArchive.ExportAgents(Host.Root, target, ids, Token), Token);
        Token.ThrowIfCancellationRequested();
        await WindowActions.DialogAsync(Owner, "Profile exported",
            Stack(ReportView(report), Text("Store this checksum separately if you plan to restore trusted settings.")), "Close");
    }

    private async Task<string?> FreshProfileAsync(string name)
    {
        var parent = await FolderAsync("Choose a parent folder for a new profile");
        if (parent == null) return null;
        return Path.Combine(parent, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
    }

    private async Task ArchiveAsync(bool restore)
    {
        if (await PickPathAsync("Select a native profile archive") is not { } path) return;
        var report = await Task.Run(() => ProfileArchive.Verify(path, Token), Token);
        Token.ThrowIfCancellationRequested();
        if (!restore)
        {
            await WindowActions.DialogAsync(Owner, "Backup verified", ReportView(report), "Close");
            return;
        }
        var target = await FreshProfileAsync("QwenPaw");
        if (target == null) return;
        var checksum = Entry(hint: "Optional SHA-256 from the original export");
        var form = Stack(ReportView(report), Text("New profile", "label"), Selectable(target, true),
            Text("By default, tools, connectors and scheduled actions are disabled. To keep them, enter an independently " +
                "saved checksum from a trusted source."), Field("Trusted checksum", checksum));
        if (!await WindowActions.DialogAsync(Owner, "Restore a copy", form, "Restore")) return;
        var trusted = Optional(checksum);
        await Task.Run(() => ProfileArchive.Restore(path, target, trusted, Token), Token);
        await ProfileReadyAsync(target);
    }

    private async Task ProfileReadyAsync(string target)
    {
        Token.ThrowIfCancellationRequested();
        await WindowActions.DialogAsync(Owner, "Profile ready",
            Stack(Text("Your open profile is unchanged. Launch QwenPaw with this option to open the new one."),
                Selectable($"--profile \"{target}\"", true)), "Close");
    }
}
