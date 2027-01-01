using Avalonia.Controls;
using QwenPaw.Portability;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Settings(bool focusLanguage = false)
    {
        Add(Text(Loc.Get("Settings.Preferences"), "title"));
        var language = new ComboBox
        {
            ItemsSource = Loc.Languages,
            SelectedItem = Loc.Languages.Single(item => item.Code == Loc.Language)
        };
        Avalonia.Automation.AutomationProperties.SetAutomationId(language, "DesktopLanguage");
        language.SelectionChanged += (_, _) =>
        {
            if (language.SelectedItem is not Loc.Choice selected || selected.Code == Loc.Language ||
                _page.IsCancellationRequested || Avalonia.Application.Current is not App app) return;
            _shell.Guard(() =>
            {
                Host.Store.SetSetting(Loc.SettingName, selected.Code);
                app.SetLanguage(selected.Code);
                _shell.Refresh();
                _content.Children.Clear();
                Settings(focusLanguage: true);
            });
        };
        var theme = Select(["System", "Light", "Dark"], Host.Store.Setting("theme") ?? "System");
        theme.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((code, _) =>
            new TextBlock { Text = Loc.Get("Settings.Theme" + code) });
        theme.SelectionChanged += (_, _) =>
        {
            if (theme.SelectedItem is not string value) return;
            _shell.Guard(() =>
            {
                Host.Store.SetSetting("theme", value);
                App.SetTheme(value);
            });
        };
        var close = Select(["Ask", "Keep", "Quit"], DesktopTray.Preference(Host));
        close.ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((code, _) =>
            new TextBlock { Text = Loc.Get("Tray." + code) });
        Avalonia.Automation.AutomationProperties.SetAutomationId(close, "DesktopCloseAction");
        close.SelectionChanged += (_, _) =>
        {
            if (close.SelectedItem is not string value || _page.IsCancellationRequested) return;
            _shell.Guard(() => Host.Store.SetSetting(DesktopTray.Setting, value == "Ask" ? null : value));
        };
        var reminders = ((MainWindow)Owner).Reminders;
        var alerts = Toggle(Loc.Get("Tray.Alerts"), reminders.Enabled);
        Avalonia.Automation.AutomationProperties.SetAutomationId(alerts, "ApprovalReminders");
        alerts.IsCheckedChanged += (_, _) =>
        {
            if (!_page.IsCancellationRequested) _shell.Guard(() => reminders.Configure(alerts.IsChecked == true));
        };
        var modifier = OperatingSystem.IsMacOS() ? "⌘" : "Ctrl";
        var interactive = Toggle(Loc.Format("Settings.EnableInteractive", Agent.Name), _shell.InteractiveAnswers);
        interactive.IsCheckedChanged += (_, _) => _shell.Guard(() =>
        {
            Host.Store.SetSetting("openui:" + _agentId, interactive.IsChecked == true ? "1" : null);
            _shell.Refresh();
        });
        var offload = Toggle(Loc.Get("Settings.AutomaticOffload"), Host.Offloads.Automatic(_agentId));
        offload.IsCheckedChanged += (_, _) => _shell.Guard(() => Host.Offloads.SetAutomatic(_agentId, offload.IsChecked == true));
        var resume = Toggle(Loc.Get("Settings.ResumeScroll"), false);
        Avalonia.Automation.AutomationProperties.SetAutomationId(resume, "ResumeImportedScroll");
        var resumeHelp = Text(Loc.Get("Settings.ResumeScrollHelp"));
        resumeHelp.IsVisible = false;
        resume.IsCheckedChanged += (_, _) => resumeHelp.IsVisible = resume.IsChecked == true;
        Add(Card(Text(Loc.Get("Settings.Appearance"), "section"), Field(Loc.Get("Settings.Language"), language),
            Field(Loc.Get("Settings.ColorTheme"), theme),
            Field(Loc.Get("Tray.Preference"), close),
            alerts, Text(Loc.Get("Tray.AlertsHelp")),
            Text(Loc.Format("Settings.Shortcuts", modifier))),
            PetSettings(),
            Card(Pair(Stack(Text(Loc.Get("Settings.ActiveAgent"), "section"), Text(Agent.Name + " · " + Agent.Id)),
                ActionButton(Loc.Get("Navigation.ManageAgents"), () => _shell.Navigate("Agents"))),
                Pair(Stack(Text(Loc.Get("Settings.DefaultProvider"), "label"), Text(Host.Provider(Agent.ProviderId).Name)),
                    ActionButton(Loc.Get("Settings.ManageModels"), () => _shell.Navigate("Models")))),
            Card(Text(Loc.Get("Settings.Interactive"), "section"), interactive,
                Text(Loc.Get("Settings.InteractiveHelp"))),
            Card(Text(Loc.Format("Settings.Offload", Agent.Name), "section"), offload,
                Text(Loc.Get("Settings.OffloadHelp"))),
            Card(Pair(Text(Loc.Format("Settings.AgentUsage", Agent.Name), "section"), ActionButton(Loc.Get("Settings.ViewReport"), UsageReportAsync)),
                ListItems(Host.Store.Usage(_agentId), usage =>
                    Stack(Text(Loc.Format("Settings.Runs", usage.ProviderId, usage.Model, usage.Runs), "label"),
                        Text(Loc.Format("Settings.Usage", usage.InputTokens, usage.OutputTokens, usage.CachedTokens))),
                    Loc.Get("Settings.NoRuns"))),
            Card(Pair(Text(Loc.Get("Settings.LocalProfile"), "section"), ActionButton(Loc.Get("Settings.RunChecks"), LocalChecksAsync)),
                Selectable(Host.Root, true),
                Text(Loc.Get("Settings.BackupHelp")),
                Row(ActionButton(Loc.Get("Settings.ExportProfile"), () => ExportProfileAsync(false)),
                    ActionButton(Loc.Get("Settings.ExportAgents"), () => ExportProfileAsync(true)),
                    ActionButton(Loc.Get("Settings.Verify"), () => ArchiveAsync(false)),
                    ActionButton(Loc.Get("Settings.RestoreProfile"), () => ArchiveAsync(true))),
                resume, resumeHelp,
                Row(ActionButton(Loc.Get("Settings.ImportWorkspace"), () => ImportAsync(resume)),
                    ActionButton(Loc.Get("Settings.ImportSource"), ReviewAgentSourceAsync),
                    ActionButton(Loc.Get("Settings.Drafts"), ShowImportedDraftsAsync))));
        if (focusLanguage) language.Focus();
    }

    private async Task UsageReportAsync()
    {
        var clock = Host.TimeZone;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, clock).DateTime);
        var from = Entry(today.AddDays(-29).ToString("yyyy-MM-dd"));
        var through = Entry(today.ToString("yyyy-MM-dd"));
        var chat = Toggle(Loc.Get("Settings.SelectedChat"), false);
        chat.IsEnabled = _shell.Chat != null;
        if (!await WindowActions.DialogAsync(Owner, Loc.Get("Settings.Report"), Stack(Text(Loc.Get("Settings.ChooseDates") + " · " + clock.Id),
            Columns(Field(Loc.Get("Settings.From"), from), Field(Loc.Get("Settings.Through"), through)), chat), Loc.Get("Settings.ViewReport"))) return;
        DateOnly Day(TextBox field) => DateOnly.ParseExact(Value(field), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var filter = new Storage.UsageFilter(_agentId, chat.IsChecked == true ? _shell.Chat?.Id : null,
            Day(from), Day(through), TimeZone: clock);
        var report = await Host.Store.UsageReportAsync(filter, Token);
        if (Token.IsCancellationRequested) return;
        var body = Stack(Text(Loc.Format("Settings.Totals", report.TotalTokens, report.Runs), "section"),
            Text(Loc.Format("Settings.UsageTotals", report.InputTokens, report.OutputTokens, report.CachedTokens)),
            ListItems(report.Rows, r => Card(Text($"{r.ProviderId} · {r.Model}", "label"),
                Text(r.Purpose + " · " + Loc.Format("Settings.Totals", r.TotalTokens, r.Runs))), Loc.Get("Settings.NoUsage")),
            new Expander
            {
                Header = Loc.Get("Settings.Breakdown"), Content = ListItems(report.Daily,
                    d => Text($"{d.Date:yyyy-MM-dd} · {d.Model} · {d.Purpose} · " + Loc.Format("Settings.Tokens", d.TotalTokens)), Loc.Get("Settings.NoActivity"))
            });
        if (await WindowActions.DialogAsync(Owner, Loc.Get("Settings.TokenUsage"), body, Loc.Get("Settings.SaveJson")))
            await _shell.Actions.SaveAsync("usage.json", System.Text.Json.JsonSerializer.Serialize(report, QwenPaw.Host.PawHost.Json));
    }

    private async Task ImportAsync(CheckBox resume)
    {
        bool resumeScroll = resume.IsChecked == true;
        resume.IsChecked = false;
        if (await FolderAsync(Loc.Get("Settings.SelectWorkspace")) is not { } source) return;
        var plan = await Task.Run(() => UpstreamMigration.Preview(source, resumeScroll, Token), Token);
        Token.ThrowIfCancellationRequested();
        var body = Stack(Text(Loc.Get("Settings.ImportReview")),
            Text(Loc.Format("Settings.ImportCounts", plan.KanbanCards, plan.Missions, plan.CreatorProjects,
                plan.ScrollSettings)),
            ListItems(plan.Agents, agent => Card(Text(agent.Name, "section"),
                Text(Loc.Format("Settings.ImportAgentCounts", agent.Chats, agent.Messages, agent.Documents,
                    agent.Skills, agent.Jobs)),
                Text(ScrollPreview(agent.Scroll)),
                new Expander { Header = Loc.Get("Settings.Files"), Content = Selectable(string.Join("\n", agent.Files), true) }),
                Loc.Get("Settings.NoAgents")), Text(string.Join("\n", plan.Warnings)));
        if (resumeScroll)
            body.Children.Insert(1, Text(Loc.Format("Settings.ResumeScrollReview", plan.ResumedScrollSummaries,
                plan.SkippedScrollCheckpoints), "label"));
        if (!await WindowActions.DialogAsync(Owner, Loc.Get("Settings.ReviewImport"), body, Loc.Get("Settings.Destination"))) return;
        if (await FreshProfileAsync("Imported-QwenPaw") is not { } target) return;
        await Task.Run(() => UpstreamMigration.Apply(source, target, plan.Fingerprint, resumeScroll, Token), Token);
        await ProfileReadyAsync(target);
    }

    internal static string ScrollPreview(MigrationScroll? scroll)
    {
        if (scroll == null) return Loc.Get("Settings.ScrollDefault");
        var days = scroll.HistoryRetentionDays switch
        {
            0 => Loc.Get("Settings.Unlimited"),
            1 => Loc.Get("Settings.OneDay"),
            var n => Loc.Format("Settings.Days", n)
        };
        var summary = scroll.GenerateSummaries ? Loc.Format("Settings.SummariesOn", scroll.SummaryTimeoutSeconds) : Loc.Get("Settings.SummariesOff");
        var format = scroll.PruneToolResults ? "Settings.ScrollDetails" : "Settings.ScrollDetailsNoPreview";
        return Loc.Format(format, Loc.Get(scroll.Enabled ? "Settings.ScrollOn" : "Settings.ScrollOff"),
            scroll.Source, scroll.TriggerRatio * 100, scroll.ReserveRatio * 100, days, summary, scroll.ToolPreviewBytes);
    }

    private static Control ReportView(ArchiveReport report)
    {
        var summary = Stack(Text(Loc.Format("Settings.ArchiveCounts", report.Agents, report.Chats, report.Jobs,
            report.Checkpoints)), Text(Loc.Format("Settings.ArchiveItems", report.CreatorProjects, report.DataSets,
            report.AnalysisResults, report.Loops, report.KanbanCards)),
            Text(Loc.Format("Settings.SharedRevisions", report.SharedSkills, report.SharedSkillRevisions)),
            Text(Loc.Format("Settings.ArchiveSize", report.FileCount, report.Bytes)),
            Text(Loc.Get("Settings.Checksum"), "label"), Selectable(report.Sha256, true));
        if (report.Excluded.Count != 0)
            summary.Children.Add(Text(Loc.Get("Settings.Excluded") + "\n" + string.Join("\n", report.Excluded)));
        return summary;
    }

    private async Task ExportProfileAsync(bool selective)
    {
        string[]? ids = null;
        if (selective)
        {
            var agents = Host.Store.Agents();
            var items = agents.Select(agent => Toggle(agent.Name + " · " + agent.Id, agent.Id == _agentId)).ToArray();
            var form = Stack(Text(Loc.Get("Settings.ExportWarning")), Stack(items));
            if (!await WindowActions.DialogAsync(Owner, Loc.Get("Settings.ExportAgents"), form, Loc.Get("Settings.ChooseFile"))) return;
            ids = agents.Where((_, index) => items[index].IsChecked == true).Select(a => a.Id).ToArray();
            if (ids.Length == 0) throw new ArgumentException(Loc.Get("Settings.ChooseAgent"));
        }
        var target = await SavePathAsync(Loc.Get("Settings.ExportNewFile"), $"QwenPaw-{DateTime.Now:yyyyMMdd-HHmmss}.zip");
        if (target == null) return;
        var report = await Task.Run(() => ids == null ? ProfileArchive.Export(Host.Root, target, Token) :
            ProfileArchive.ExportAgents(Host.Root, target, ids, Token), Token);
        Token.ThrowIfCancellationRequested();
        await WindowActions.DialogAsync(Owner, Loc.Get("Settings.Exported"),
            Stack(ReportView(report), Text(Loc.Get("Settings.KeepChecksum"))), Loc.Get("Settings.Close"));
    }

    private async Task<string?> FreshProfileAsync(string name)
    {
        var parent = await FolderAsync(Loc.Get("Settings.ParentFolder"));
        if (parent == null) return null;
        return Path.Combine(parent, $"{name}-{DateTime.Now:yyyyMMdd-HHmmss}");
    }

    private async Task ArchiveAsync(bool restore)
    {
        if (await PickPathAsync(Loc.Get("Settings.SelectArchive")) is not { } path) return;
        var report = await Task.Run(() => ProfileArchive.Verify(path, Token), Token);
        Token.ThrowIfCancellationRequested();
        if (!restore)
        {
            await WindowActions.DialogAsync(Owner, Loc.Get("Settings.Verified"), ReportView(report), Loc.Get("Settings.Close"));
            return;
        }
        var target = await FreshProfileAsync("QwenPaw");
        if (target == null) return;
        var checksum = Entry(hint: Loc.Get("Settings.OptionalChecksum"));
        var form = Stack(ReportView(report), Text(Loc.Get("Settings.NewProfile"), "label"), Selectable(target, true),
            Text(Loc.Get("Settings.DisabledByDefault")), Field(Loc.Get("Settings.TrustedChecksum"), checksum));
        if (!await WindowActions.DialogAsync(Owner, Loc.Get("Settings.RestoreCopy"), form, Loc.Get("Settings.Restore"))) return;
        var trusted = Optional(checksum);
        await Task.Run(() => ProfileArchive.Restore(path, target, trusted, Token), Token);
        await ProfileReadyAsync(target);
    }

    private async Task ProfileReadyAsync(string target)
    {
        Token.ThrowIfCancellationRequested();
        await WindowActions.DialogAsync(Owner, Loc.Get("Settings.Ready"),
            Stack(Text(Loc.Get("Settings.LaunchProfile")),
                Selectable($"--profile \"{target}\"", true)), Loc.Get("Settings.Close"));
    }
}
