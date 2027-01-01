using Avalonia.Controls;
using QwenPaw.Market;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Skills()
    {
        if (_tab == "Shared pool")
        {
            SharedPool();
            return;
        }
        var workspace = Host.Workspace(_agentId);
        var market = new SkillMarket(workspace);
        Add(Pair(Text("Skills for " + Agent.Name, "title"), Row(
            ActionButton("Import", async () =>
            {
                if (await PickPathAsync("Choose a SKILL.md or ZIP archive") is not { } path) return;
                SkillPreview preview;
                if (string.Equals(Path.GetExtension(path), ".md", StringComparison.OrdinalIgnoreCase))
                {
                    if (new FileInfo(path).Length > 256 * 1024) throw new InvalidDataException("SKILL.md is too large.");
                    preview = market.PreviewMarkdown(await File.ReadAllTextAsync(path, Token));
                }
                else preview = await market.PreviewArchiveAsync(path, Token);
                await ReviewAsync(market, preview);
            }),
            ActionButton("Revisions", async () =>
            {
                var name = await _shell.Actions.AskAsync("Skill revisions", "Current or removed package name", "");
                if (!string.IsNullOrWhiteSpace(name)) await SkillHistoryAsync(market, name.Trim());
            }),
            ActionButton("New skill", () => EditSkillAsync(null), "primary"))));
        if (Tabs("Installed", "Catalog", "Shared pool") == "Catalog")
        {
            Catalog();
            return;
        }

        var query = Entry(hint: "Filter installed skills");
        var list = Stack();
        void Search()
        {
            list.Children.Clear();
            list.Children.Add(ListItems(market.ListInstalled(Value(query)), skill =>
            {
                var actions = Row(ActionButton(skill.Enabled ? "Disable" : "Enable", async () =>
                {
                    if (!skill.Enabled)
                    {
                        string content = workspace.ReadSkill(skill.Name);
                        var scan = SkillMarket.ScanMarkdown(content);
                        if (scan.Blocked)
                        {
                            await WindowActions.DialogAsync(Owner, "Review required", ScanResults(scan), "Close");
                            return;
                        }
                        if (!await WindowActions.DialogAsync(Owner, "Enable " + skill.Name,
                            Stack(Text("Review the instructions this agent will be able to use."), ScanResults(scan),
                                Selectable(content, true)), "Enable"))
                            return;
                        if (content != workspace.ReadSkill(skill.Name))
                            throw new IOException("The skill changed. Review it again.");
                    }
                    workspace.SetSkillEnabled(skill.Name, !skill.Enabled);
                    await ReloadAsync();
                }, skill.Enabled ? "active" : null),
                    ActionButton("View", () => WindowActions.DialogAsync(Owner, skill.Name,
                        Selectable(workspace.ReadSkill(skill.Name), true), "Close"), "flat"));
                actions.Children.Add(ActionButton("Scan", () => WindowActions.DialogAsync(Owner, "Skill scan",
                    ScanResults(market.ScanInstalled(skill.Name)), "Close"), "flat"));
                if (skill.Enabled)
                    actions.Children.Add(ActionButton("Use in chat", () => _shell.PrepareSkill(skill.Name), "primary"));
                if (!skill.BuiltIn)
                {
                    actions.Children.Add(ActionButton("Copy to pool", () => CopyToPoolAsync(skill.Name), "flat"));
                    if (!skill.Managed) actions.Children.Add(ActionButton("Edit", () => EditSkillAsync(skill), "flat"));
                    if (skill.Managed) actions.Children.Add(ActionButton("Revisions", () => SkillHistoryAsync(market, skill.Name)));
                    actions.Children.Add(ActionButton("Remove", async () =>
                    {
                        var removal = skill.Managed ? market.PreviewRemoval(skill.Name) : null;
                        if (!await _shell.Actions.ConfirmAsync("Remove skill?", skill.Name, "Remove")) return;
                        if (removal != null) market.Uninstall(removal);
                        else workspace.DeleteSkill(skill.Name);
                        await ReloadAsync();
                    }, "danger"));
                }
                var source = skill.BuiltIn ? "Built in" : skill.Source + " " + skill.Version;
                return Card(Pair(Text(skill.Name, "section"), Text(source.Trim() + (skill.Modified ? " · Modified" : ""))),
                    Text(skill.Description), actions);
            }, "No matching skills."));
        }
        Add(Pair(query, ActionButton("Filter", Search)), list);
        Search();
    }

    private async Task EditSkillAsync(InstalledSkill? skill)
    {
        var workspace = Host.Workspace(_agentId);
        var name = Entry(skill?.Name, "my-skill");
        name.IsReadOnly = skill != null;
        var original = skill == null ? null : workspace.ReadSkill(skill.Name);
        var body = Entry(original, "Describe when to use this skill, then write its instructions.", 12);
        body.Classes.Add("code");
        if (!await WindowActions.DialogAsync(Owner, skill == null ? "Create skill" : "Edit skill",
            Stack(Field("Name", name), Field("SKILL.md", body),
                Text("Saving instructions disables this skill until you review and enable it.")), "Save")) return;
        if (skill == null ? workspace.ListSkills().Any(s => s.Name.Equals(Value(name), StringComparison.OrdinalIgnoreCase)) :
            workspace.ReadSkill(skill.Name) != original)
        {
            await PreserveAsync(body.Text, "The skill already exists or was edited elsewhere.");
            return;
        }
        var content = body.Text ?? "";
        if (!content.StartsWith("---", StringComparison.Ordinal))
            content = $"---\nname: {Value(name)}\ndescription: {Value(name)}\n---\n\n{content}";
        workspace.SaveSkill(Value(name), content);
        _tab = "Installed";
        await ReloadAsync("Saved. Review and enable the skill to use it.");
    }

    private void Catalog()
    {
        var source = Select(SkillMarket.Providers, "qwenpaw");
        var query = Entry(hint: "Search the selected catalog");
        var list = Stack();
        async Task SearchAsync(string provider, string term, int page)
        {
            using var client = SkillMarket.CreateCatalogClient();
            var market = new SkillMarket(Host.Workspace(_agentId), client);
            var results = await market.SearchAsync(term, provider, page, cancellationToken: Token);
            list.Children.Clear();
            var previous = ActionButton("Previous", () => SearchAsync(provider, term, page - 1));
            var next = ActionButton("Next", () => SearchAsync(provider, term, page + 1));
            previous.IsEnabled = page > 1;
            next.IsEnabled = results.HasMore;
            list.Children.Add(Pair(Text($"{provider} · Page {page}"), Row(previous, next)));
            list.Children.Add(ListItems(results.Results, item =>
            {
                var review = ActionButton(item.UpdateAvailable ? "Review update" : "Preview", async () =>
                {
                    using var download = SkillMarket.CreateCatalogClient();
                    var packages = new SkillMarket(Host.Workspace(_agentId), download);
                    var installed = packages.ListInstalled().SingleOrDefault(s => s.Managed &&
                        s.Source == item.Source && s.Slug == item.Slug);
                    var preview = item.UpdateAvailable && installed != null
                        ? await packages.PreviewUpdateAsync(installed.Name, item, Token)
                        : await packages.PreviewAsync(item, Token);
                    await ReviewAsync(packages, preview);
                });
                return Card(Pair(Text(item.Name, "section"), review),
                    Text($"{item.Author} · {item.Version}" + (item.Installed ? " · Installed" : "")), Text(item.Description));
            }, "No matching packages."));
        }
        Add(Card(Text("Search sends the query to the selected catalog. Review each package before installing it."),
            Columns(Field("Source", source), Field("Keywords", query)),
            ActionButton("Search catalog", () => SearchAsync((string)source.SelectedItem!, Value(query), 1), "primary")), list);
    }

    private Control ScanResults(SkillScanReport scan) => Stack(
        Text($"{scan.FilesScanned} files checked · {scan.Findings.Count} findings · {scan.HighestSeverity}", "label"),
        ListItems(scan.Findings, f => Stack(Text($"{f.Severity} · {f.File} · line {f.Line} · {f.RuleId}"),
            Text(f.Message), Text(f.Remediation, "muted")), "No rules matched. Check the instructions before enabling."));

    private async Task SkillHistoryAsync(SkillMarket market, string name)
    {
        var versions = market.History(name);
        if (versions.Count == 0) { _shell.Report("No earlier package revisions are available.", false); return; }
        var labels = versions.Select(v => $"{v.CapturedUtc.LocalDateTime:g} · {v.Version} · {v.Revision[..12]}").ToArray();
        var selected = Select(labels, labels[0]);
        if (!await WindowActions.DialogAsync(Owner, name, Field("Earlier revision", selected), "Review")) return;
        if (selected.SelectedIndex >= 0)
            await ReviewAsync(market, market.PreviewRollback(name, versions[selected.SelectedIndex].Revision));
    }

    private async Task ReviewAsync(SkillMarket market, SkillPreview preview)
    {
        Token.ThrowIfCancellationRequested();
        var body = Stack(Text(preview.Description), Text($"{preview.Source} · {preview.Version}"),
            Selectable(preview.Sha256, true), Text(string.Join(", ", preview.Files)), ScanResults(preview.Scan));
        foreach (var warning in preview.Warnings) body.Children.Add(Text(warning, "error"));
        body.Children.Add(Selectable(preview.Markdown, true));
        var action = preview.IsRollback ? "Restore revision" : preview.IsUpdate ? "Update" : "Install";
        if (preview.Scan.Blocked)
        {
            await WindowActions.DialogAsync(Owner, "Blocked · " + preview.Name, body, "Close");
            return;
        }
        if (!await WindowActions.DialogAsync(Owner, preview.Name, body, action)) return;
        if (preview.IsRollback) market.Rollback(preview);
        else if (preview.IsUpdate) market.Update(preview);
        else market.Install(preview);
        _tab = "Installed";
        await ReloadAsync("Skill installed. Enable it after reviewing the instructions.");
    }
}
