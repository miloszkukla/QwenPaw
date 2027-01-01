using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task ScrollLimitsAsync()
    {
        var settings = ScrollOptions.Load(Host.Store, _agentId);
        var prune = Toggle("Preview long tool results", settings.PruneToolResults);
        var retain = Toggle("Keep longer file and command results in chat history", settings.KeepLongToolResults);
        var preview = Entry(settings.ToolPreviewBytes.ToString(CultureInfo.InvariantCulture));
        var page = Entry(settings.RecallPageBytes.ToString(CultureInfo.InvariantCulture));
        var timeout = Entry(settings.SummaryTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        AutomationProperties.SetAutomationId(prune, "PruneToolResults");
        AutomationProperties.SetAutomationId(retain, "KeepLongToolResults");
        AutomationProperties.SetAutomationId(preview, "ToolPreviewBytes");
        AutomationProperties.SetAutomationId(page, "RecallPageBytes");
        AutomationProperties.SetAutomationId(timeout, "SummaryTimeoutSeconds");
        preview.IsEnabled = prune.IsChecked == true;
        prune.IsCheckedChanged += (_, _) => preview.IsEnabled = prune.IsChecked == true;

        var form = Stack(Text("Scroll keeps the original result in history. Limits apply to the model’s working context."),
            prune, Field("Tool preview in bytes · 512 to 4,000,000", preview),
            Text("With previews off, a long result can fill the active turn. Scroll can still fold older results under pressure."),
            retain,
            Text("Save up to 1,000,000 characters per local result for recall. Saved text can contain private data and travels with your chat exports. Extended results always use previews."),
            Field("History page in bytes · 512 to 100,000", page),
            Text("Recall pages keep their own limit so the model can follow the next page link."),
            Field("Summary timeout in seconds · up to 3,600", timeout),
            Text("The timeout includes preparation, generation and one retry."));

        static int Bytes(TextBox field) => int.TryParse(Value(field), NumberStyles.None,
            CultureInfo.InvariantCulture, out int n) ? n : throw new ArgumentException("Enter a whole number of bytes.");
        ScrollOptions Read()
        {
            if (!double.TryParse(Value(timeout), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
                throw new ArgumentException("Enter the timeout in seconds, for example 90 or 60.5.");
            return ScrollOptions.Load(Host.Store, _agentId) with
            {
                PruneToolResults = prune.IsChecked == true,
                KeepLongToolResults = retain.IsChecked == true,
                ToolPreviewBytes = prune.IsChecked == true ? Bytes(preview) : settings.ToolPreviewBytes,
                RecallPageBytes = Bytes(page),
                SummaryTimeoutSeconds = seconds
            };
        }

        if (!await WindowActions.DialogAsync(Owner, "Scroll limits", form, "Save limits",
            validate: () => Read().Validate(), token: Token)) return;
        Read().Save(Host.Store, _agentId);
        _shell.Context.Reload();
        await ReloadAsync("Scroll limits saved.");
    }
}
