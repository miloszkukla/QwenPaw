using System.Buffers.Text;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public partial class ChatPage
{
    private const int LongPaste = 10_000;
    private static readonly UTF8Encoding PasteEncoding = new(false, true);

    internal Func<Window, CancellationToken, Task<string?>> ReadPasteText { get; set; } = ClipboardTextAsync;
    internal Task PendingPaste { get; private set; } = Task.CompletedTask;

    // TextBox raises this for the platform paste gestures and the editor's Paste command.
    private void InitializePaste() => Input.PastingFromClipboard += Paste;

    private void Paste(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!PendingPaste.IsCompleted || _model is not { InChat: true, HasComposer: true } model ||
            TopLevel.GetTopLevel(this) is not Window owner || ComposerPresenter is not { } presenter ||
            !string.IsNullOrEmpty(presenter.PreeditText) || Input.IsReadOnly ||
            !Input.IsEffectivelyEnabled || !Input.IsEffectivelyVisible) return;
        PendingPaste = PasteAsync(model, owner, presenter);
    }

    private static async Task<string?> ClipboardTextAsync(Window owner, CancellationToken token)
    {
        if (owner.Clipboard is not { } clipboard) return null;
        using var data = await clipboard.TryGetDataAsync();
        token.ThrowIfCancellationRequested();
        if (data == null || !data.Formats.Contains(DataFormat.Text) || data.Formats.Contains(DataFormat.File) ||
            data.Formats.Contains(DataFormat.Bitmap)) return null;
        return await data.TryGetTextAsync();
    }

    private static string? AttachmentLimit(ShellModel model, int bytes)
    {
        if (bytes > ToolMedia.FileLimit) return Loc.Get("Paste.TooLarge");
        if (model.Attachments.Count >= 10) return Loc.Get("ChatActions.AttachmentLimit");
        int remaining = ToolMedia.RequestLimit - bytes;
        foreach (var file in model.Attachments)
        {
            if (!Base64.IsValid(file.DataBase64, out var length) || length > remaining)
                return Loc.Get("Paste.TotalLimit");
            remaining -= length;
        }
        return model.AddFilesCommand.CanExecute(null) ? null : Loc.Get("Paste.Unavailable");
    }

    private async Task PasteAsync(ShellModel model, Window owner, TextPresenter presenter)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(model.Lifetime);
        var target = (model.Agent.Id, model.Chat?.Id, model.Chat?.StorageId);
        var draft = model.Draft;
        var selection = (Input.SelectionStart, Input.SelectionEnd, Input.CaretIndex);
        bool choosing = false;
        bool Current() => !stop.IsCancellationRequested && model == _model && model.HasComposer && model.InChat &&
            target == (model.Agent.Id, model.Chat?.Id, model.Chat?.StorageId) &&
            (model.Chat == null || model.Chat.AgentId == model.Agent.Id) &&
            Input.DataContext == model && TopLevel.GetTopLevel(this) == owner && Input.IsEffectivelyVisible && Input.IsEffectivelyEnabled &&
            !Input.IsReadOnly && presenter == ComposerPresenter && string.IsNullOrEmpty(presenter.PreeditText) &&
            model.Draft == draft && (Input.Text ?? "") == draft &&
            selection == (Input.SelectionStart, Input.SelectionEnd, Input.CaretIndex);
        if (!Current()) return;

        // A focus change can finish a pending read synchronously inside a property notification.
        bool watching = true;
        void Invalidate()
        {
            if (watching && !stop.IsCancellationRequested) stop.Cancel();
        }
        void Changed(object? sender, PropertyChangedEventArgs e)
        {
            if (!Current()) Invalidate();
        }
        void EditorChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty ||
                e.Property == TextBox.CaretIndexProperty || e.Property == TextBox.TextProperty ||
                e.Property == TextBox.IsReadOnlyProperty || e.Property == IsEffectivelyEnabledProperty ||
                e.Property == IsVisibleProperty || e.Property == DataContextProperty ||
                e.Property == TextPresenter.PreeditTextProperty && !string.IsNullOrEmpty(presenter.PreeditText)) Invalidate();
        }
        void Lost(object? sender, FocusChangedEventArgs e)
        {
            if (!choosing) Invalidate();
        }
        void Cancel(object? sender, EventArgs e) => Invalidate();
        void FilesChanged(object? sender, NotifyCollectionChangedEventArgs e) => Invalidate();

        model.PropertyChanged += Changed;
        model.Attachments.CollectionChanged += FilesChanged;
        model.AddFilesCommand.CanExecuteChanged += Cancel;
        Input.PropertyChanged += EditorChanged;
        presenter.PropertyChanged += EditorChanged;
        Input.LostFocus += Lost;
        DataContextChanged += Cancel;
        DetachedFromVisualTree += Cancel;
        string? text;
        Attachment? attachment = null;
        try
        {
            text = await ReadPasteText(owner, stop.Token).WaitAsync(stop.Token);
            if (!Current() || string.IsNullOrEmpty(text)) return;
            if (text.Contains('\0')) throw new InvalidDataException();
            int bytes = PasteEncoding.GetByteCount(text);
            if (text.Length > LongPaste)
            {
                choosing = true;
                var clear = Input.ClearSelectionOnLostFocus;
                Input.SetCurrentValue(TextBox.ClearSelectionOnLostFocusProperty, false);
                PasteChoice choice;
                try
                {
                    choice = await PasteDialog.ChooseAsync(owner, text.Length, AttachmentLimit(model, bytes), stop.Token);
                }
                finally
                {
                    Input.SetCurrentValue(TextBox.ClearSelectionOnLostFocusProperty, clear);
                    choosing = false;
                }
                if (!Current()) return;
                Input.Focus();
                if (!Current() || choice == PasteChoice.Cancel) return;
                if (choice == PasteChoice.Attach)
                {
                    if (AttachmentLimit(model, bytes) != null) return;
                    using var content = new MemoryStream(PasteEncoding.GetBytes(text), writable: false);
                    attachment = await PawHost.AttachmentAsync($"prompt-{Guid.NewGuid():N}.md", content, stop.Token);
                    if (!Current() || AttachmentLimit(model, bytes) != null) return;
                }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (Current()) model.Report(Loc.Get("Paste.Failed"));
            return;
        }
        finally
        {
            watching = false;
            model.PropertyChanged -= Changed;
            model.Attachments.CollectionChanged -= FilesChanged;
            model.AddFilesCommand.CanExecuteChanged -= Cancel;
            Input.PropertyChanged -= EditorChanged;
            presenter.PropertyChanged -= EditorChanged;
            Input.LostFocus -= Lost;
            DataContextChanged -= Cancel;
            DetachedFromVisualTree -= Cancel;
        }

        if (!Current()) return;
        if (attachment != null) model.Attachments.Add(attachment);
        else Input.SelectedText = text;
    }
}
