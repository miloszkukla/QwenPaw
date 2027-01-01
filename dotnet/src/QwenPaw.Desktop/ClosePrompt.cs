using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace QwenPaw.Desktop;

internal static class ClosePrompt
{
    internal sealed record Result(string Choice, bool Remember);

    internal static Task<Result?> AskAsync(Window owner, bool hide)
    {
        string title = Loc.Get("Tray.Title");
        var dialog = new Window
        {
            Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
        };
        var remember = new CheckBox { Content = Loc.Get("Tray.Remember") };
        AutomationProperties.SetAutomationId(remember, "RememberClose");
        Button Choice(string key, string style)
        {
            var button = new Button
            {
                Content = Loc.Get("Tray." + key), Classes = { style },
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center
            };
            AutomationProperties.SetAutomationId(button, "Close" + key);
            button.Click += (_, _) => dialog.Close(new Result(key, remember.IsChecked == true));
            return button;
        }
        var cancel = new Button
        {
            Content = Loc.Get("Tray.Cancel"), IsCancel = true, Classes = { "flat" },
            HorizontalAlignment = HorizontalAlignment.Center
        };
        cancel.Click += (_, _) => dialog.Close(null);
        var keep = Choice("Keep", "primary");
        dialog.Content = new StackPanel
        {
            Margin = new(24), Spacing = 12,
            Children =
            {
                new TextBlock { Text = title, Classes = { "section" }, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Loc.Get(hide ? "Tray.Hidden" : "Tray.Minimized"), TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Loc.Get("Tray.Stop"), TextWrapping = TextWrapping.Wrap },
                remember, keep, Choice("Quit", "flat"), cancel
            }
        };
        dialog.Opened += (_, _) => keep.Focus();
        return dialog.ShowDialog<Result?>(owner);
    }
}
