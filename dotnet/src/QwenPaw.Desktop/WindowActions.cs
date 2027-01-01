using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Host;

namespace QwenPaw.Desktop;

public sealed partial class WindowActions(Window owner) : IWindowActions
{
    public Task<bool> ConfirmAsync(string title, string message, string confirm) =>
        DialogAsync(owner, title, new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, confirm);

    public async Task<bool> ReviewDesktopAsync(string title, string details, CancellationToken token)
    {
        bool approved = false;
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            token.ThrowIfCancellationRequested();
            if (!owner.IsVisible) return;
            approved = await DialogAsync(owner, title, new SelectableTextBlock
            {
                Text = details, TextWrapping = TextWrapping.Wrap
            }, "Allow once", token: token);
        });
        return approved && !token.IsCancellationRequested;
    }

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
                or TimeZoneNotFoundException or InvalidTimeZoneException or KeyNotFoundException)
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

    public async Task ShowReceivedAsync(IReadOnlyList<ReceivedFile> files, Func<ReceivedFile, Task<byte[]>> read,
        Action<ReceivedFile> remove, CancellationToken token)
    {
        var body = new StackPanel { Spacing = 16 };
        var empty = new TextBlock { Text = "No files have been delivered to this conversation.", TextWrapping = TextWrapping.Wrap };
        if (files.Count == 0) body.Children.Add(empty);
        foreach (var file in files)
        {
            var save = new Button { Content = "Save copy", Classes = { "primary" } };
            var forget = new Button { Content = "Remove" };
            AutomationProperties.SetName(save, "Save copy of " + file.Name);
            AutomationProperties.SetName(forget, "Remove " + file.Name);
            var feedback = new TextBlock { IsVisible = false, TextWrapping = TextWrapping.Wrap };
            var row = new StackPanel
            {
                Spacing = 6, Children =
                {
                    new SelectableTextBlock { Text = file.Name, TextWrapping = TextWrapping.Wrap, Classes = { "label" } },
                    new TextBlock { Text = $"{file.MediaType} · {file.SizeBytes:N0} bytes · {file.CreatedAt.LocalDateTime:g}",
                        TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { save, forget } },
                    feedback
                }
            };
            body.Children.Add(row);
            async Task ActAsync(bool saving)
            {
                if (TopLevel.GetTopLevel(body) is not Window dialog) return;
                row.IsEnabled = false;
                try
                {
                    if (saving)
                    {
                        using var selection = await dialog.StorageProvider.SaveFilePickerAsync(new()
                        {
                            SuggestedFileName = file.Name, Title = "Save a copy", ShowOverwritePrompt = true
                        });
                        if (selection == null) return;
                        var bytes = await read(file);
                        await using var stream = await selection.OpenWriteAsync();
                        if (stream.CanSeek) stream.SetLength(0);
                        await stream.WriteAsync(bytes, token);
                        feedback.Text = "Copy saved.";
                        feedback.IsVisible = true;
                    }
                    else if (await new WindowActions(dialog).ConfirmAsync("Remove file?",
                        $"Remove the received copy of “{file.Name}” from this chat? The workspace file will stay in place.", "Remove"))
                    {
                        remove(file);
                        body.Children.Remove(row);
                        if (body.Children.Count == 0) body.Children.Add(empty);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    feedback.Text = ex.Message;
                    feedback.IsVisible = true;
                }
                finally { row.IsEnabled = true; }
            }
            save.Click += async (_, _) => await ActAsync(true);
            forget.Click += async (_, _) => await ActAsync(false);
        }
        await DialogAsync(owner, "Received files", body, "Close", token: token);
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
