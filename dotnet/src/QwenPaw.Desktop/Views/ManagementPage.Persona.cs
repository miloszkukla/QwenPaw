using Avalonia.Controls;
using QwenPaw.Workspace;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task PersonaAsync()
    {
        var current = Host.Persona(_agentId);
        var workspace = Host.Workspace(_agentId);
        var language = Select(["en", "zh", "ru"], current.Language);
        var onboarding = Toggle("Include the setup guide on future turns", current.Onboarding);
        var memory = Toggle("Include long-term memory and matching notes automatically", current.AutomaticMemory);
        var list = Stack();
        var order = current.Files?.ToList() ?? WorkspaceService.DefaultPersonaFiles.ToList();
        var candidates = await Task.Run(workspace.ListPersonaFiles, Token);
        if (_tab != "Persona" || Token.IsCancellationRequested) return;
        var names = candidates.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var additional = Select(names.Order(), names.Order().FirstOrDefault() ?? "");
        additional.IsEnabled = names.Count > 0;
        void Populate()
        {
            list.Children.Clear();
            if (order.Count == 0) list.Children.Add(Text("Only the agent’s base instructions will be used for its persona."));
            for (int i = 0; i < order.Count; i++)
            {
                int index = i;
                var file = order[i];
                void Move(int target)
                {
                    order.RemoveAt(index);
                    order.Insert(target, file);
                    Populate();
                }
                var up = ActionButton("Up", () => Move(index - 1), "flat");
                var down = ActionButton("Down", () => Move(index + 1), "flat");
                up.IsEnabled = i > 0;
                down.IsEnabled = i + 1 < order.Count;
                var row = Row(up, down, ActionButton("Remove", () => { order.RemoveAt(index); Populate(); }, "flat"));
                if (names.Contains(file)) row.Children.Insert(0, ActionButton("View", async () =>
                {
                    var text = await workspace.ReadTextAsync(file, Token);
                    await WindowActions.DialogAsync(Owner, file, Selectable(text, true), "Close");
                }));
                list.Children.Add(Pair(Text($"{i + 1}.  {file}", names.Contains(file) ? "body" : "error"), row));
            }
        }
        Populate();
        var add = ActionButton("Add file", () =>
        {
            if (additional.SelectedItem is not string file) return;
            if (!order.Contains(file, StringComparer.OrdinalIgnoreCase)) order.Add(file);
            Populate();
        });
        add.IsEnabled = additional.IsEnabled;
        Add(Card(Text("System prompt files", "section"),
            Text("The agent reads these workspace documents in order on every turn. Remove a file here to exclude it from the prompt. Edit its contents under Files."),
            list, Pair(Field("Add from workspace", additional), add),
            Row(ActionButton("Use defaults", () =>
            {
                order = WorkspaceService.DefaultPersonaFiles.ToList();
                Populate();
            }), ActionButton("Preview saved persona", async () =>
            {
                var preview = await workspace.BuildPersonaAsync(Token);
                await WindowActions.DialogAsync(Owner, "Saved persona", Selectable(preview, true), "Close");
            }))),
            Card(Text("Templates and memory", "section"), Field("Template language", language),
                Text("Choose English (en), Chinese (zh) or Russian (ru). Changing language updates unedited templates and preserves your changes."),
                onboarding, memory,
                Text("Memory search remains available as a tool. A selected MEMORY.md is always included when accessible."),
                ActionButton("Save persona", async () =>
                {
                    var draft = current with
                    {
                        Files = [.. order], Language = (string)language.SelectedItem!,
                        AutomaticMemory = memory.IsChecked == true, Onboarding = onboarding.IsChecked == true
                    };
                    await Task.Run(() => Host.SavePersona(_agentId, draft), Token);
                    await ReloadAsync("Persona saved. Changes apply on the next turn.");
                }, "primary")));
    }
}
