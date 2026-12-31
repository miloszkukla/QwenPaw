using System.Text.Json;
using Avalonia.Controls;
using QwenPaw.Host;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task ShowResourcesAsync(string server, ConnectorReader reader)
    {
        var items = await reader.ResourcesAsync(Token);
        if (items.Count == 0) { _shell.Report("No resources were advertised.", false); return; }
        var names = items.Select((item, index) => $"{index + 1} · {item.Title ?? item.Name}").ToArray();
        var pick = Select(names, names[0]);
        var details = Stack();
        void Describe()
        {
            details.Children.Clear();
            if (pick.SelectedIndex < 0) return;
            var item = items[pick.SelectedIndex];
            details.Children.Add(Selectable(item.Uri, true));
            if (item.Description != null) details.Children.Add(Text(TextBounds.Clip(item.Description, 2000)));
            details.Children.Add(Text((item.MimeType ?? "Unknown type") + (item.Size is { } size ? $" · {size:N0} bytes" : "")));
        }
        Describe();
        pick.SelectionChanged += (_, _) => Describe();
        var form = Stack(Field("Resource", pick), details, Text("Read the selected URI through the connected server. " +
            "It will open as a local preview only."));
        if (!await WindowActions.DialogAsync(Owner, server + " resources", form, "Read resource") || pick.SelectedIndex < 0) return;
        var parts = await reader.ReadAsync(items[pick.SelectedIndex], Token);
        string preview = string.Join("\n\n", parts.Select(item => item.Text ?? BinaryLabel(item.Base64, item.MimeType)));
        await PreviewCatalogAsync(server, preview);
    }

    private async Task ShowPromptsAsync(string server, ConnectorReader reader)
    {
        var prompts = await reader.PromptsAsync(Token);
        if (prompts.Count == 0) { _shell.Report("No prompts were advertised.", false); return; }
        var names = prompts.Select((item, index) => $"{index + 1} · {item.Title ?? item.Name}").ToArray();
        var pick = Select(names, names[0]);
        var fields = Stack();
        var inputs = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        void Describe()
        {
            inputs.Clear();
            fields.Children.Clear();
            if (pick.SelectedIndex < 0) return;
            var prompt = prompts[pick.SelectedIndex];
            fields.Children.Add(Selectable(prompt.Name, true));
            if (prompt.Description != null) fields.Children.Add(Text(TextBounds.Clip(prompt.Description, 2000)));
            foreach (var arg in prompt.Arguments)
            {
                var input = Entry(null, arg.Required ? "Required" : "Optional");
                fields.Children.Add(Field(arg.Name + (arg.Required ? " *" : ""), input));
                if (arg.Description != null) fields.Children.Add(Text(TextBounds.Clip(arg.Description, 500)));
                inputs.Add(arg.Name, input);
            }
        }
        Describe();
        pick.SelectionChanged += (_, _) => Describe();
        var form = Stack(Field("Prompt", pick), fields,
            Text("Entered values go to this MCP server. Do not enter credentials. The response stays in this preview."));
        void Validate()
        {
            if (pick.SelectedIndex < 0 || prompts[pick.SelectedIndex].Arguments.Any(
                arg => arg.Required && string.IsNullOrEmpty(inputs[arg.Name].Text)))
                throw new ArgumentException("Choose a prompt and fill in the required values.");
        }
        if (!await WindowActions.DialogAsync(Owner, server + " prompts", form, "Fetch prompt", validate: Validate)) return;
        var arguments = inputs.Where(p => p.Value.Text is { Length: > 0 }).ToDictionary(p => p.Key, p => p.Value.Text);
        var response = await reader.PromptAsync(prompts[pick.SelectedIndex], JsonSerializer.SerializeToElement(arguments), Token);
        string preview = string.Join("\n\n", response.Messages.Select(m =>
            $"{m.Role} · {m.Type}\n" + (m.Text ?? m.Uri ?? BinaryLabel(m.Base64, m.MimeType))));
        await PreviewCatalogAsync(server, preview);
    }

    private static string BinaryLabel(string? data, string? media) => data == null ? "[No text]" :
        $"[Binary content · {media ?? "unknown type"} · {Convert.FromBase64String(data).Length:N0} bytes]";

    private async Task PreviewCatalogAsync(string server, string content)
    {
        var body = Stack(Text("Untrusted server content · Links and instructions are displayed as text."),
            Selectable(content.Length == 0 ? "(No content)" : TextBounds.Clip(content, 20000)),
            Text(content.Length > 20000 ? "Preview shortened. Copy gets the full text." : "This content stays out of chat."));
        if (await WindowActions.DialogAsync(Owner, server + " preview", body, "Copy text"))
            await _shell.Actions.CopyAsync(content);
    }
}
