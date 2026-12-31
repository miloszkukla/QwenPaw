using Avalonia.Controls;
using QwenPaw.Workspace;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Security()
    {
        var current = Host.Security(_agentId);
        bool media = Host.MediaToolsEnabled(_agentId);
        var isolated = Toggle("Require an isolated shell", current.Isolation == WorkspaceIsolation.Required);
        var paths = Entry(string.Join('\n', current.ProtectedPaths ?? []), "private/\n**/*.confidential", 4);
        var denied = Entry(string.Join(", ", current.DeniedTools ?? []), "Comma-separated workspace tool IDs");
        var rules = current.DenyRules?.ToList() ?? [];
        var extra = Stack();
        var result = Text("");
        var check = ActionButton("Test isolation", async () =>
        {
            result.Text = "Testing a temporary isolated process…";
            var status = await WorkspaceService.CheckIsolationAsync(Token);
            result.Text = (status.Available ? "Available · " : "Unavailable · ") + status.Detail;
        });
        void RenderRules()
        {
            extra.Children.Clear();
            extra.Children.Add(ListItems(rules.ToArray(), rule => Pair(Stack(
                Text($"{rule.Id} · {rule.Tool} · {rule.Parameter}", "label"), Selectable(rule.Pattern, true)),
                ActionButton("Remove", () =>
                {
                    rules.Remove(rule);
                    RenderRules();
                }, "flat")), "No extra argument rules."));
        }
        RenderRules();
        var add = ActionButton("Add rule", async () =>
        {
            var id = Entry(hint: "no-exports");
            var tool = Entry(hint: "write_file");
            var parameter = Entry(hint: "file_path");
            var pattern = Entry(hint: "^exports/");
            var form = Stack(Field("Rule ID", id), Columns(Field("Tool", tool), Field("Argument", parameter)),
                Field("Block values matching this regular expression", pattern),
                Text("Matching ignores case. Use a non-backtracking expression."));
            if (!await WindowActions.DialogAsync(Owner, "Block a workspace action", form, "Add rule")) return;
            rules.Add(new(Value(id), Value(tool), Value(parameter), Value(pattern)));
            RenderRules();
        });
        Add(Card(Text("Shell isolation", "section"),
                Text(Agent.ShellEnabled ? "Shell access is enabled. Every command needs approval." :
                    "Shell access is off. Change it in Agents if needed."),
                isolated, Text("On Linux with Bubblewrap, the command sees a read-only copy of allowed workspace files and has no network access. " +
                    "Required isolation blocks execution when unavailable."), Row(check), result),
            Card(Text("File and tool restrictions", "section"),
                Text("These rules add to built-in protections. Protected paths also block access through the workspace editor and unisolated shell."),
                Field("Protected paths or globs, one per line", paths), Field("Blocked workspace tools", denied)),
            Card(Pair(Text("Argument rules", "section"), add), extra),
            Row(ActionButton("Save protection", async () =>
            {
                var files = Value(paths).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                Host.SaveSecurity(_agentId, new(isolated.IsChecked == true ? WorkspaceIsolation.Required : WorkspaceIsolation.None,
                    files, Values(denied), rules));
                await ReloadAsync("Workspace protection saved.");
            }, "primary")),
            Card(Text("Media and file delivery", "section"),
                Text("Allow " + Agent.Name + " to request media from this workspace or send a copy to your local chat. " +
                    "You approve each file. Media views can send content to your model. Local Whisper handles audio when configured."),
                Text("Views accept up to 2 MiB. Deliveries accept up to 16 MiB and stay in Received files until removed.", "muted"),
                Row(ActionButton(media ? "Disable media tools" : "Enable media tools", async () =>
                {
                    Host.EnableMediaTools(_agentId, !media);
                    await ReloadAsync(media ? "Media tools disabled." : "Media tools enabled for new turns.");
                }))));
    }
}
