using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task LegacySummaryTrustIsOffByDefaultAndConsumedBeforeTheFolderPicker()
    {
        await WithWindowAsync(async (window, _) =>
        {
            window.Model.Navigate("Settings");
            await DrawAsync(window, "scroll-import-settings");
            var toggle = Element<CheckBox>(window, "ResumeImportedScroll");
            Assert.False(toggle.IsChecked);
            var help = window.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Text == Loc.Get("Settings.ResumeScrollHelp"));
            Assert.False(help.IsVisible);
            toggle.IsChecked = true;
            Assert.True(help.IsVisible);
            var import = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.Content?.ToString() == Loc.Get("Settings.ImportWorkspace"));
            import.BringIntoView();
            await DrawAsync(window, "scroll-import-review");
            import.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(toggle.IsChecked);
            Assert.False(help.IsVisible);
            window.Model.Navigate("Models");
            window.Model.Navigate("Settings");
            await UntilAsync(() => window.GetVisualDescendants().OfType<CheckBox>()
                .Any(b => b.Content?.ToString() == Loc.Get("Settings.ResumeScroll")));
            Assert.False(Element<CheckBox>(window, "ResumeImportedScroll").IsChecked);
        });
    }
}
