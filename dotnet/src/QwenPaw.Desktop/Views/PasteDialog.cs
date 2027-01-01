using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace QwenPaw.Desktop.Views;

internal enum PasteChoice { Cancel, Attach, Insert }

internal static class PasteDialog
{
    internal static async Task<PasteChoice> ChooseAsync(Window owner, int count, string? limit, CancellationToken token)
    {
        string title = Loc.Get("Paste.Title");
        var dialog = new Window
        {
            Title = title, Width = 440, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Icon = owner.Icon
        };
        AutomationProperties.SetAutomationId(dialog, "LongTextPaste");
        Button Choice(PasteChoice choice)
        {
            var label = Loc.Get("Paste." + choice);
            var button = new Button
            {
                Content = label, IsDefault = choice == PasteChoice.Insert, IsCancel = choice == PasteChoice.Cancel,
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center
            };
            AutomationProperties.SetName(button, label);
            AutomationProperties.SetAutomationId(button, "Paste" + choice);
            button.Click += (_, _) => dialog.Close(choice);
            return button;
        }

        var insert = Choice(PasteChoice.Insert);
        insert.Classes.Add("primary");
        var attach = Choice(PasteChoice.Attach);
        attach.IsEnabled = limit == null;
        var cancel = Choice(PasteChoice.Cancel);
        cancel.Classes.Add("flat");
        dialog.Content = new StackPanel
        {
            Margin = new(24), Spacing = 12,
            Children =
            {
                new TextBlock { Text = title, Classes = { "section" }, TextWrapping = TextWrapping.Wrap },
                new TextBlock { Text = Loc.Format("Paste.Characters", count), Classes = { "muted" } },
                insert, attach,
                new TextBlock { Text = limit, IsVisible = limit != null, TextWrapping = TextWrapping.Wrap },
                cancel
            }
        };
        dialog.Opened += (_, _) => insert.Focus();
        token.ThrowIfCancellationRequested();
        using var dismiss = token.Register(() => Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close(PasteChoice.Cancel);
        }));
        return await dialog.ShowDialog<PasteChoice>(owner);
    }
}
