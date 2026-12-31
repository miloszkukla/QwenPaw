using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Host;

namespace QwenPaw.Desktop;

public sealed class WindowActions(Window owner) : IWindowActions
{
    public Task<bool> ConfirmAsync(string title, string message, string confirm) =>
        DialogAsync(owner, title, new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, confirm);

    public async Task<string?> AskAsync(string title, string label, string value = "", bool multiline = false)
    {
        var input = new TextBox
        {
            Text = value, MinHeight = multiline ? 180 : 38, TextWrapping = TextWrapping.Wrap,
            AcceptsReturn = multiline
        };
        AutomationProperties.SetName(input, label);
        input.AttachedToVisualTree += (_, _) => { input.Focus(); input.SelectAll(); };
        var body = new StackPanel { Spacing = 8, Children = { new TextBlock { Text = label }, input } };
        return await DialogAsync(owner, title, body, "Save", !multiline) ? input.Text : null;
    }

    public static async Task<bool> DialogAsync(Window owner, string title, Control body, string verb, bool defaultAction = false,
        Action? validate = null, CancellationToken token = default)
    {
        var dialog = new Window
        {
            Title = title, Width = 510, MaxHeight = Math.Max(400, Math.Min(owner.Bounds.Height - 40, 780)),
            MinWidth = 390, SizeToContent = SizeToContent.Height, CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, Icon = owner.Icon
        };
        var cancel = new Button { Content = "Cancel", IsCancel = true, IsVisible = verb != "Close" };
        var accept = new Button { Content = verb, Classes = { "primary" }, IsDefault = defaultAction, IsCancel = verb == "Close" };
        cancel.Click += (_, _) => dialog.Close(false);
        var feedback = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap, Classes = { "label" } };
        AutomationProperties.SetName(feedback, "Validation error");
        accept.Click += (_, _) =>
        {
            try { validate?.Invoke(); }
            catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException or InvalidDataException
                or IOException or InvalidOperationException or UnauthorizedAccessException
                or TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                feedback.Text = ex.Message;
                feedback.IsVisible = true;
                return;
            }
            dialog.Close(true);
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, accept } };
        var titleBlock = new TextBlock { Text = title, Classes = { "section" }, Margin = new Thickness(0, 0, 0, 20) };
        var scroll = new ScrollViewer { Content = body };
        DockPanel.SetDock(titleBlock, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(feedback, Dock.Bottom);
        feedback.Margin = new Thickness(0, 12, 0, 0);
        buttons.Margin = new Thickness(0, 20, 0, 0);
        dialog.Content = new DockPanel
        {
            Margin = new Thickness(24), Children = { titleBlock, buttons, feedback, scroll }
        };
        token.ThrowIfCancellationRequested();
        using var pending = token.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (dialog.IsVisible) dialog.Close(false);
        }));
        return await dialog.ShowDialog<bool>(owner);
    }

    public async Task CopyAsync(string text)
    {
        var clipboard = owner.Clipboard ?? throw new InvalidOperationException("The clipboard is unavailable.");
        await clipboard.SetTextAsync(text);
    }

    public async Task<string?> PickAudioAsync()
    {
        var selection = await owner.StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Transcribe audio",
            FileTypeFilter = [new FilePickerFileType("Audio")
            {
                Patterns = ["*.wav", "*.mp3", "*.flac", "*.ogg", "*.webm", "*.m4a", "*.aac"]
            }]
        });
        using var file = selection.SingleOrDefault();
        return file?.TryGetLocalPath();
    }

    public async Task<IReadOnlyList<Attachment>> PickFilesAsync()
    {
        var selection = await owner.StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Attach files", AllowMultiple = true
        });
        var result = new List<Attachment>();
        foreach (var file in selection)
        {
            using (file)
            await using (var stream = await file.OpenReadAsync())
                result.Add(await PawHost.AttachmentAsync(file.Name, stream, default));
        }
        return result;
    }

    public async Task<bool> SaveAsync(string name, string text)
    {
        using var selection = await owner.StorageProvider.SaveFilePickerAsync(new()
        {
            SuggestedFileName = name, Title = "Save file", ShowOverwritePrompt = true
        });
        if (selection == null) return false;
        await using var stream = await selection.OpenWriteAsync();
        if (stream.CanSeek) stream.SetLength(0);
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(text);
        return true;
    }
}
