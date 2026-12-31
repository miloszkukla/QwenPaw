using Avalonia.Controls;
using QwenPaw.Market;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Skills()
    {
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
            ActionButton("New skill", () => EditSkillAsync(null), "primary"))));
        if (Tabs("Installed", "Catalog") == "Catalog")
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
                        if (!await WindowActions.DialogAsync(Owner, "Enable " + skill.Name,
                            Stack(Text("Review the instructions this agent will be able to use."), Selectable(content, true)), "Enable"))
                            return;
                        if (content != workspace.ReadSkill(skill.Name))
                            throw new IOException("The skill changed. Review it again.");
                    }
                    workspace.SetSkillEnabled(skill.Name, !skill.Enabled);
                    await ReloadAsync();
                }, skill.Enabled ? "active" : null),
                    ActionButton("View", () => WindowActions.DialogAsync(Owner, skill.Name,
                        Selectable(workspace.ReadSkill(skill.Name), true), "Close"), "flat"));
                if (!skill.BuiltIn)
                {
                    if (!skill.Managed) actions.Children.Add(ActionButton("Edit", () => EditSkillAsync(skill), "flat"));
                    actions.Children.Add(ActionButton("Remove", async () =>
                    {
                        if (!await _shell.Actions.ConfirmAsync("Remove skill?", skill.Name, "Remove")) return;
                        if (skill.Managed) market.Remove(skill.Name, skill.Revision);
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
                    await ReviewAsync(packages, await packages.PreviewAsync(item, Token));
                });
                return Card(Pair(Text(item.Name, "section"), review),
                    Text($"{item.Author} · {item.Version}" + (item.Installed ? " · Installed" : "")), Text(item.Description));
            }, "No matching packages."));
        }
        Add(Card(Text("Search sends the query to the selected catalog. Review each package before installing it."),
            Columns(Field("Source", source), Field("Keywords", query)),
            ActionButton("Search catalog", () => SearchAsync((string)source.SelectedItem!, Value(query), 1), "primary")), list);
    }

    private async Task ReviewAsync(SkillMarket market, SkillPreview preview)
    {
        Token.ThrowIfCancellationRequested();
        var body = Stack(Text(preview.Description), Text($"{preview.Source} · {preview.Version}"),
            Selectable(preview.Sha256, true), Text(string.Join(", ", preview.Files)));
        foreach (var warning in preview.Warnings) body.Children.Add(Text(warning, "error"));
        body.Children.Add(Selectable(preview.Markdown, true));
        if (!await WindowActions.DialogAsync(Owner, preview.Name, body, preview.IsUpdate ? "Update" : "Install")) return;
        if (preview.IsUpdate) market.Update(preview);
        else market.Install(preview);
        _tab = "Installed";
        await ReloadAsync("Skill installed. Enable it after reviewing the instructions.");
    }
}
