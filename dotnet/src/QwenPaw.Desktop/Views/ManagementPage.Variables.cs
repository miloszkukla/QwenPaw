using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.Variables;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task VariablesAsync()
    {
        Add(Text("Environment variables", "section"),
            Text("Save private values for this agent. Each shell approval lists the variable names the command can read. " +
                "Search keys are selected separately under Connections → Web tools."));
        if (!Host.VariablesConfigured)
        {
            Add(Card(Text("No key configured", "label"),
                Text($"Set {PawHost.VariablesKeyName} to a Base64-encoded 32-byte random key in your secret manager. " +
                    "Keep it outside this profile and restart QwenPaw with it in the environment.")));
            return;
        }

        using var store = Host.OpenVariables(_agentId);
        var snapshot = await store.ListAsync(Token);
        if (_tab != "Variables" || Token.IsCancellationRequested) return;
        var entries = snapshot.Variables;
        Add(Pair(Text($"{entries.Count} saved · {entries.Count(v => v.AllowShell)} available to shell commands"),
            Row(ActionButton("Shell access", EditAccessAsync), ActionButton("Add variable", () => EditAsync(null), "primary"))));
        Add(ListItems(entries, variable => Card(Pair(
            Stack(Text(variable.Name, "label"), Text(variable.AllowShell ? "Available to approved commands" : "Private")),
            Row(ActionButton("Replace value", () => EditAsync(variable.Name)), ActionButton("Delete", async () =>
            {
                if (!await _shell.Actions.ConfirmAsync("Delete variable", $"Remove {variable.Name} from this agent?", "Delete")) return;
                using var vault = Host.OpenVariables(_agentId);
                await vault.DeleteAsync(variable.Name, snapshot.Revision, Token);
                await ReloadAsync("Variable removed.");
            }, "danger")))), "Add a variable to make it available for explicit connections."));
        if (entries.Count > 1)
            Add(ActionButton("Delete selected variables", RemoveManyAsync));
        Add(Text("Profile exports omit these encrypted files. Losing the external key prevents recovery."));

        async Task EditAsync(string? existing)
        {
            var name = Entry(existing, "TAVILY_API_KEY");
            name.IsReadOnly = existing != null;
            var secret = new TextBox { PasswordChar = '●', IsUndoEnabled = false, MaxLength = 8192 };
            try
            {
                if (!await WindowActions.DialogAsync(Owner, existing == null ? "Add a variable" : "Replace a value",
                    Stack(Field("Name", name), Field("Private value", secret),
                        Text("Use a single line. Names are case insensitive. Saved values stay hidden.")), "Save",
                    validate: () =>
                    {
                        if (!VariableStore.IsNameAllowed(Value(name))) throw new ArgumentException("Choose an unreserved variable name.");
                        if (existing == null && entries.Any(e => e.Name.Equals(Value(name), StringComparison.OrdinalIgnoreCase)))
                            throw new ArgumentException("That name exists. Choose Replace value instead.");
                        if (string.IsNullOrEmpty(secret.Text)) throw new ArgumentException("Enter the value to save.");
                    }, token: Token)) return;
                using var vault = Host.OpenVariables(_agentId);
                await vault.SetAsync(Value(name), secret.Text!, expectedRevision: snapshot.Revision, cancellationToken: Token);
                await ReloadAsync("Variable saved.");
            }
            finally { secret.Text = ""; }
        }

        async Task EditAccessAsync()
        {
            var choices = entries.Select(v => Toggle(v.Name, v.AllowShell)).ToArray();
            if (!await WindowActions.DialogAsync(Owner, "Shell access",
                Stack(Text("Only allow trusted commands to see these values. Redaction cannot prevent a command from copying or sending them."),
                    Stack(choices)), "Apply", token: Token)) return;
            using var vault = Host.OpenVariables(_agentId);
            await vault.SelectShellAsync(choices.Where(c => c.IsChecked == true).Select(c => (string)c.Content!), snapshot.Revision, Token);
            await ReloadAsync("Shell access saved.");
        }

        async Task RemoveManyAsync()
        {
            var choices = entries.Select(v => Toggle(v.Name, false)).ToArray();
            if (!await WindowActions.DialogAsync(Owner, "Select variables to delete", Stack(choices), "Review", token: Token)) return;
            var names = choices.Where(c => c.IsChecked == true).Select(c => (string)c.Content!).ToArray();
            if (names.Length == 0 || !await _shell.Actions.ConfirmAsync("Delete variables", string.Join(", ", names), "Delete")) return;
            using var vault = Host.OpenVariables(_agentId);
            await vault.DeleteManyAsync(names, snapshot.Revision, Token);
            await ReloadAsync("Variables removed.");
        }
    }
}
