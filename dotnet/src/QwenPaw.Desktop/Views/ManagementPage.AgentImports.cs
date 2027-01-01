using Avalonia.Automation;
using Avalonia.Controls;
using QwenPaw.AgentImport;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task ReviewAgentSourceAsync()
    {
        var provider = Select(Enum.GetNames<ImportProvider>(), nameof(ImportProvider.Codex));
        var home = Entry();
        var data = Entry(hint: "Optional folder containing globalStorage");
        Control Folder(string title, TextBox input)
        {
            AutomationProperties.SetName(input, title);
            return Field(title, Pair(input, ActionButton("Browse", async () =>
            {
                if (await FolderAsync(title) is { } path) input.Text = path;
            })));
        }
        var ide = Folder("Qoder user data", data);
        ide.IsVisible = false;
        provider.SelectionChanged += (_, _) =>
        {
            home.Text = data.Text = "";
            ide.IsVisible = provider.SelectedItem?.ToString() == nameof(ImportProvider.Qoder);
        };
        var body = Stack(Text("Choose a local data folder to inspect for " + Agent.Name + ". " +
            "A preview can show private messages and notes. No provider is contacted."),
            Field("Import from", provider), Folder("Source folder", home), ide,
            Text("For Codex, select the folder containing sessions. For Qoder, select the folder containing projects."));
        if (!await WindowActions.DialogAsync(Owner, "Import Codex or Qoder", body, "Preview", validate: () =>
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(Value(home), "Source folder");
        }, token: Token)) return;
        var source = new AgentSource(Enum.Parse<ImportProvider>((string)provider.SelectedItem!), Value(home), Optional(data));
        var importer = new AgentImporter(Host.Store);
        var review = await Task.Run(() => importer.Preview(source, _agentId, Token), Token);
        Token.ThrowIfCancellationRequested();
        var choices = new HashSet<string>();
        var status = Text("0 selected", "label");
        var filter = Select(["All types", .. review.Assets.Select(a => a.Kind.ToString()).Distinct().Order()], "All types");
        var search = Entry(hint: "Filter by title");
        var results = Stack();
        Control Item(ImportAsset asset)
        {
            var choose = Toggle(asset.Kind.ToString(), choices.Contains(asset.Key));
            choose.IsEnabled = !asset.Existing;
            choose.IsCheckedChanged += (_, _) =>
            {
                if (choose.IsChecked == true) choices.Add(asset.Key);
                else choices.Remove(asset.Key);
                status.Text = $"{choices.Count} selected";
            };
            var detail = asset.Kind == ImportKind.Conversation
                ? $"{asset.MessageCount} messages · {asset.OmittedTools} tool records omitted"
                : asset.Schedule == null ? "Disabled draft" : $"Disabled draft · {asset.Schedule} {asset.TimeZone}";
            return Card(choose, Text(asset.Name, "label"), Selectable(asset.Snippet),
                Text(asset.Existing ? "Already imported" : detail));
        }
        void RefreshResults()
        {
            var kind = filter.SelectedItem as string;
            var items = review.Assets.Where(a => (kind == "All types" || a.Kind.ToString() == kind) &&
                a.Name.Contains(Value(search), StringComparison.OrdinalIgnoreCase)).ToArray();
            results.Children.Clear();
            results.Children.Add(ListItems(items, Item, "No matching items.", 8));
        }
        search.TextChanged += (_, _) => RefreshResults();
        filter.SelectionChanged += (_, _) => RefreshResults();
        RefreshResults();
        var preview = Stack(Text($"Import into {Agent.Name}. Conversations start archived. Skills, notes, schedules and " +
            "connection names remain disabled drafts. Review content before using it."),
            Columns(Field("Kind", filter), Field("Search", search)), status);
        if (review.Warnings.Length > 0) preview.Children.Add(Selectable(string.Join("\n", review.Warnings)));
        preview.Children.Add(results);
        if (!await WindowActions.DialogAsync(Owner, $"Review {source.Provider} import", preview, "Import selected", validate: () =>
        {
            if (choices.Count == 0) throw new ArgumentException("Select at least one new item.");
        }, token: Token)) return;
        var selected = choices.ToArray();
        var receipt = await Task.Run(() => importer.Apply(source, _agentId, review.Fingerprint, selected, Token), Token);
        if (Token.IsCancellationRequested) return;
        _shell.Refresh();
        await WindowActions.DialogAsync(Owner, "Import complete", Stack(
            Text($"{receipt.ChatIds.Length} archived chats · {receipt.Messages} messages · " +
                $"{receipt.DraftKeys.Length} disabled drafts · {receipt.SkippedKeys.Length} skipped"),
            Text("Open Archived in the sidebar for conversations or Imported drafts in Settings for other items.")),
            "Close", token: Token);
    }

    private async Task ShowImportedDraftsAsync()
    {
        var importer = new AgentImporter(Host.Store);
        var saved = await Task.Run(() => importer.Drafts(_agentId), Token);
        Token.ThrowIfCancellationRequested();
        if (saved.Length == 0) { _shell.Report("No imported drafts for this agent.", false); return; }
        var picker = Select(saved.Select((d, i) => $"{i + 1} · {d.Provider} · {d.Draft.Kind}"), "");
        var title = Text("", "label");
        var detail = Selectable("");
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            var item = saved[picker.SelectedIndex].Draft;
            title.Text = item.Name;
            detail.Text = (item.Schedule == null ? "" : $"{item.Schedule}  {item.TimeZone}\n\n") +
                (item.Content.Length > 0 ? item.Content : "Only the name was imported.");
        };
        picker.SelectedIndex = 0;
        var body = Stack(Text("Review only. No draft is enabled or scheduled."), Field("Draft", picker), title, detail);
        if (!await WindowActions.DialogAsync(Owner, "Imported drafts", body, "Discard draft…", token: Token)
            || picker.SelectedIndex < 0) return;
        var selected = saved[picker.SelectedIndex];
        if (!await _shell.Actions.ConfirmAsync("Discard this draft?", selected.Draft.Name, "Discard")) return;
        if (await Task.Run(() => importer.DiscardDraft(_agentId, selected.Key), Token))
            await ReloadAsync("Imported draft discarded.");
    }
}
