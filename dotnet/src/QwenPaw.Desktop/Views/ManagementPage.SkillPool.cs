using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using QwenPaw.Host;
using QwenPaw.Market;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private string? _bundledLanguage;

    private void SharedPool()
    {
        var pool = Host.SharedSkills;
        Add(Pair(Text("Shared skill pool", "title"), Row(
            ActionButton("Import package", async () =>
            {
                if (await PickPathAsync("Choose a SKILL.md or ZIP archive") is not { } path) return;
                await ReviewPoolAsync(pool, await PawHost.ReadPoolFileAsync(pool, path, null, Token));
            }),
            ActionButton("Revisions", async () =>
            {
                var name = await _shell.Actions.AskAsync("Pool revisions", "Current or removed pool name");
                if (!string.IsNullOrWhiteSpace(name)) await PoolHistoryAsync(pool, name.Trim());
            }),
            ActionButton("New pool skill", () => EditPoolAsync(pool, null), "primary"))));
        Tabs("Installed", "Catalog", "Shared pool");
        Add(Text("This pool belongs to your profile. Choose the agents that receive each revision. New and updated copies stay disabled until you review them in Installed."));
        var language = Select(["In the pool", "Packaged · English", "Packaged · Chinese"],
            _bundledLanguage switch { "en" => "Packaged · English", "zh" => "Packaged · Chinese", _ => "In the pool" });
        var filter = Entry(hint: "Name or description");
        var list = Stack(Text("Loading local skills…"));
        Add(Columns(Field("Source", language), Field("Filter skills", filter)), list);
        language.SelectionChanged += async (_, _) =>
        {
            _bundledLanguage = language.SelectedIndex switch { 1 => "en", 2 => "zh", _ => null };
            await _shell.GuardAsync(() => ReloadAsync());
        };
        _ = _shell.GuardAsync(async () =>
        {
            string? culture = _bundledLanguage;
            var items = await Task.Run(() => pool.List(), Token);
            var bundled = culture == null ? null : await Task.Run(() => pool.ListBuiltIns(culture), Token);
            if (!list.IsAttachedToVisualTree() || Token.IsCancellationRequested) return;
            void Search()
            {
                bool Matches(string value) => value.Contains(Value(filter), StringComparison.OrdinalIgnoreCase);
                list.Children.Clear();
                if (bundled != null)
                {
                    list.Children.Add(ListItems(bundled.Where(b => Matches(b.PoolName)).ToArray(), item =>
                    {
                        var status = item.Blocked ? "Unavailable" : item.UpdateAvailable ? "Update available" :
                            item.Installed ? "In the pool" : "Packaged";
                        var copy = ActionButton(item.Installed ? "Review update" : "Add to pool", async () =>
                        {
                            var current = items.FirstOrDefault(x => x.Name == item.PoolName);
                            var preview = pool.PreviewBuiltIn(item.Name, item.Language, current?.Revision);
                            await ReviewPoolAsync(pool, preview);
                        });
                        copy.IsEnabled = !item.Blocked && (!item.Installed || item.UpdateAvailable);
                        return Card(Pair(Text(item.PoolName, "label"), copy), Text(status + " · " + item.Version));
                    }, "No matching packaged skills."));
                    return;
                }
                list.Children.Add(ListItems(items.Where(i => Matches(i.Name) || Matches(i.Description)).ToArray(), item =>
                {
                    List<Control> actions =
                    [
                        ActionButton("Distribute", () => DistributeAsync(item.Name), "primary"),
                        ActionButton("Review", () => WindowActions.DialogAsync(Owner, item.Name,
                            PoolContents(pool.Inspect(item.Name)), "Close", token: Token))
                    ];
                    if (!item.BuiltIn)
                    {
                        actions.Add(ActionButton("Edit", () => EditPoolAsync(pool, pool.Inspect(item.Name))));
                        actions.Add(ActionButton("Replace package", async () =>
                        {
                            if (await PickPathAsync("Choose the replacement package") is not { } file) return;
                            var source = await PawHost.ReadPoolFileAsync(pool, file, item.Revision, Token);
                            if (source.Name != item.Name) throw new InvalidOperationException("Select the same skill.");
                            await ReviewPoolAsync(pool, source);
                        }));
                    }
                    actions.Add(ActionButton("Revisions", () => PoolHistoryAsync(pool, item.Name), "flat"));
                    actions.Add(ActionButton("Remove", async () =>
                    {
                        var source = pool.Inspect(item.Name);
                        if (!await WindowActions.DialogAsync(Owner, "Remove from pool?",
                            Stack(Text("Copies already in agent workspaces will stay there."), PoolContents(source)),
                            "Remove from pool", token: Token)) return;
                        pool.Remove(source);
                        await ReloadAsync("Removed from the pool.");
                    }, "danger"));
                    return Card(Pair(Text(item.Name, "section"), Text(item.Version, "label")), Text(item.Description), Row([.. actions]));
                }, "No matching skills in the pool. Add one from Installed or choose a packaged source."));
            }
            filter.TextChanged += (_, _) => Search();
            Search();
        });
    }

    private Control PoolContents(SkillPoolReview review)
    {
        var content = Stack(Text(review.Name, "section"), Text(review.Description),
            Text("Package SHA-256", "label"), Selectable(review.Sha256, true), ScanResults(review.Scan));
        foreach (var warning in review.Warnings) content.Children.Add(Text(warning, "error"));
        content.Children.Add(Selectable(review.Markdown, true));
        return content;
    }

    private async Task ReviewPoolAsync(SkillPool pool, SkillPoolReview review)
    {
        string action = review.Scan.Blocked ? "Close" : review.IsUpdate ? "Update pool" : "Save to pool";
        if (!await WindowActions.DialogAsync(Owner, "Review shared skill", PoolContents(review), action, token: Token)
            || review.Scan.Blocked) return;
        var saved = await Task.Run(() => pool.Save(review), Token);
        _tab = "Shared pool";
        _bundledLanguage = null;
        await ReloadAsync($"Saved {saved.Name} to the pool. Agent copies are unchanged.");
    }

    private async Task CopyToPoolAsync(string name)
    {
        var pool = Host.SharedSkills;
        var current = pool.List().FirstOrDefault(s => s.Name == name);
        var source = pool.PreviewUpload(new(_agentId, Host.Workspace(_agentId)), name, current?.Revision);
        await ReviewPoolAsync(pool, source);
    }

    private async Task EditPoolAsync(SkillPool pool, SkillPoolReview? original)
    {
        var entry = Entry(original?.Markdown ?? "---\nname: new-skill\ndescription: When to use this skill\n---\n", lines: 14);
        entry.Classes.Add("code");
        AutomationProperties.SetAutomationId(entry, "PoolMarkdown");
        if (!await WindowActions.DialogAsync(Owner, original == null ? "Create shared skill" : "Edit shared skill",
            Stack(Text("Include the name and description in the Markdown header."), Field("SKILL.md", entry)),
            "Review changes", token: Token)) return;
        var preview = pool.PreviewSave(entry.Text ?? "", original?.Revision);
        if (original != null && original.Name != preview.Name) throw new InvalidOperationException("Keep the original skill name.");
        await ReviewPoolAsync(pool, preview);
    }

    private async Task PoolHistoryAsync(SkillPool pool, string name)
    {
        var history = pool.History(name);
        if (history.Count == 0) throw new InvalidOperationException("There are no earlier revisions.");
        var current = pool.List().FirstOrDefault(x => x.Name == name);
        var labels = history.Select(r => $"{r.CapturedUtc.LocalDateTime:g} · {r.Revision[..12]}").ToArray();
        var selection = Select(labels, labels[0]);
        if (!await WindowActions.DialogAsync(Owner, name, Field("Earlier revision", selection),
            "Review revision", token: Token)) return;
        var preview = pool.PreviewRollback(name, history[selection.SelectedIndex].Revision, current?.Revision);
        await ReviewPoolAsync(pool, preview);
    }

    private async Task DistributeAsync(string name)
    {
        var agents = Host.Store.Agents();
        var choices = agents.Select(agent =>
        {
            var box = Toggle("", false);
            box.Content = new TextBlock { Text = agent.Name + " · " + agent.Id };
            AutomationProperties.SetAutomationId(box, "PoolTarget-" + agent.Id);
            return box;
        }).ToArray();
        if (!await WindowActions.DialogAsync(Owner, "Distribute " + name,
            Stack(Text("Choose up to 64 agents. Each workspace is checked before any changes."), Stack(choices)),
            "Review distribution", validate: () =>
            {
                if (choices.Count(c => c.IsChecked == true) is < 1 or > SkillPool.MaximumTargets)
                    throw new ArgumentException("Select between one and 64 agents.");
            }, token: Token)) return;
        var ids = agents.Where((_, i) => choices[i].IsChecked == true).Select(a => a.Id).ToArray();
        var plan = await Task.Run(() => Host.ReviewDistribution(name, ids, Token), Token);
        var body = Stack(Text("New and updated skills will be disabled. Conflicts are skipped."),
            Targets(plan.Targets), PoolContents(plan.Source));
        bool canApply = plan.Targets.Any(t => t.Status is SkillPoolStatus.Install or SkillPoolStatus.Update);
        if (!await WindowActions.DialogAsync(Owner, "Review distribution", body,
            canApply ? "Apply to selected agents" : "Close", token: Token) || !canApply) return;
        var result = await Task.Run(() => Host.Distribute(plan, Token), Token);
        await WindowActions.DialogAsync(Owner, "Distribution results", Targets(result), "Close", token: Token);

        static StackPanel Targets(IReadOnlyList<SkillPoolResult> rows) =>
            Stack(rows.Select(t => Stack(Text($"{t.AgentId} · {t.Status}", "label"), Text(t.Message))).ToArray());
    }
}
