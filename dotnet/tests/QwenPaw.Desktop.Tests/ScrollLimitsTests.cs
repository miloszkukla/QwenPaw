using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ScrollLimitsValidateAsOneEditAndKeepSeparateHistoryPageAndSummaryBudgets()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var original = new ScrollOptions(ReserveRatio: .18, TriggerRatio: .72, ToolPreviewBytes: 1200, HistoryRetentionDays: 11);
            original.Save(host.Store, "default");
            window.Model.Navigate("Models");
            await UntilAsync(() => Named(window, "Context") != null);
            Press(Named(window, "Context")!);
            await UntilAsync(() => Named(window, "Scroll limits") != null);
            Press(Named(window, "Scroll limits")!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            var preview = Element<TextBox>(dialog, "ToolPreviewBytes");
            Assert.Equal("1200", preview.Text);
            var retain = Element<CheckBox>(dialog, "KeepLongToolResults");
            Assert.False(retain.IsChecked);
            retain.IsChecked = true;
            Element<CheckBox>(dialog, "PruneToolResults").IsChecked = false;
            Assert.False(preview.IsEnabled);
            Element<TextBox>(dialog, "RecallPageBytes").Text = "511";
            Element<TextBox>(dialog, "SummaryTimeoutSeconds").Text = "42.25";
            Press(Named(dialog, "Save limits")!);
            Assert.True(dialog.IsVisible);
            Assert.Equal(original, ScrollOptions.Load(host.Store, "default"));
            Element<TextBox>(dialog, "RecallPageBytes").Text = "4800";
            Press(Named(dialog, "Save limits")!);
            var expected = original with { PruneToolResults = false, SummaryTimeoutSeconds = 42.25, RecallPageBytes = 4800, KeepLongToolResults = true };
            await UntilAsync(() => ScrollOptions.Load(host.Store, "default") == expected);
        });
    }
}
