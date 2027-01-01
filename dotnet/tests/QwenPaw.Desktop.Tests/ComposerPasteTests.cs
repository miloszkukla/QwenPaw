using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static readonly string LongClipboardText = "## Example\r\n\t" + new string('a', 10_000) + "\n\n    日本語 🌿  ";

    private static async Task<(ChatPage Page, TextBox Input)> PasteEditor(MainWindow window, PawHost host,
        string draft = "123456789")
    {
        window.Model.SelectChat(host.CreateChat("default", "Clipboard test", "codex"));
        window.Model.Draft = draft;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        window.UpdateLayout();
        var input = Element<TextBox>(window, "ComposerInput");
        input.Focus();
        input.CaretIndex = draft.Length;
        input.ClearSelection();
        return (input.FindAncestorOfType<ChatPage>()!, input);
    }

    private static async Task<Window> OpenPasteDialog(MainWindow window, TextBox input, string text)
    {
        // WithWindowAsync runs under the headless platform, which supplies an in-memory clipboard.
        await window.Clipboard!.SetTextAsync(text);
        input.Paste();
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        var dialog = Assert.Single(window.OwnedWindows, w => AutomationProperties.GetAutomationId(w) == "LongTextPaste");
        dialog.UpdateLayout();
        return dialog;
    }

    private static async Task FinishPaste(ChatPage page, Window dialog, string action)
    {
        var button = Element<Button>(dialog, action);
        Assert.True(button.IsEffectivelyEnabled);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await page.PendingPaste.WaitAsync(TimeSpan.FromSeconds(4));
        Assert.False(dialog.IsVisible);
    }

    [AvaloniaFact]
    public async Task ComposerPasteUsesPlatformGesturesAndCountsOnlyThePastedText()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var draft = new string('d', 6000);
            var (page, input) = await PasteEditor(window, host, draft);
            int reads = 0;
            var read = page.ReadPasteText;
            page.ReadPasteText = (owner, token) => { reads++; return read(owner, token); };
            string part = new string('p', 4999) + "\n";
            await window.Clipboard!.SetTextAsync(part);
            window.KeyPressQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowLeft, RawInputModifiers.None);
            input.CaretIndex = draft.Length;
            Assert.Equal(0, reads);
            var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.V, command);
            window.KeyReleaseQwerty(PhysicalKey.V, command);
            await page.PendingPaste;
            Assert.Equal(1, reads);
            Assert.Equal(draft + part, window.Model.Draft);
            await window.Clipboard!.SetTextAsync(new string('t', 10_000));
            if (OperatingSystem.IsMacOS()) input.Paste();
            else
            {
                window.KeyPressQwerty(PhysicalKey.Insert, RawInputModifiers.Shift);
                window.KeyReleaseQwerty(PhysicalKey.Insert, RawInputModifiers.Shift);
            }
            await page.PendingPaste.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(2, reads);
            Assert.Equal(draft + part + new string('t', 10_000), input.Text);
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(window.Model.Attachments);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ComposerPasteInsertsTheOriginalClipboardOverTheSelectionAndSupportsUndo()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var (page, input) = await PasteEditor(window, host);
            input.SelectionStart = 6;
            input.SelectionEnd = 2;
            var dialog = await OpenPasteDialog(window, input, LongClipboardText);
            Assert.Equal("Paste long text", dialog.Title);
            Assert.Equal("123456789", window.Model.Draft);
            Assert.True(Element<Button>(dialog, "PasteInsert").IsDefault);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                x => x.Text == $"{LongClipboardText.Length} characters");
            Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<TextBlock>(), x => x.Text?.Contains("## Example") == true);
            await window.Clipboard!.SetTextAsync("later clipboard");
            dialog.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await page.PendingPaste.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal("12" + LongClipboardText + "789", window.Model.Draft);
            Assert.Equal(window.Model.Draft, input.Text);
            Assert.Equal(2 + LongClipboardText.Length, input.CaretIndex);
            Assert.True(input.IsFocused);
            Assert.Empty(input.SelectedText);
            Assert.True(input.CanUndo);
            input.Undo();
            Assert.Equal("123456789", window.Model.Draft);
            Assert.Empty(window.Model.Attachments);
            Assert.Empty(host.Store.Runs());
            Assert.Empty(host.Store.History(window.Model.Chat!.Id));
        });
    }

    [AvaloniaFact]
    public async Task ComposerPasteAttachesExactUtf8MarkdownInMemoryAndPreservesTheSelection()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var (page, input) = await PasteEditor(window, host);
            input.SelectionStart = 2;
            input.SelectionEnd = 5;
            var payloads = new[] { LongClipboardText, new string('é', ToolMedia.FileLimit / 2) };
            foreach (var text in payloads)
            {
                var dialog = await OpenPasteDialog(window, input, text);
                await FinishPaste(page, dialog, "PasteAttach");
                var file = window.Model.Attachments.Last();
                Assert.StartsWith("prompt-", file.Name);
                Assert.EndsWith(".md", file.Name);
                Assert.Equal("text/markdown", file.MediaType);
                Assert.Equal(Encoding.UTF8.GetBytes(text), Convert.FromBase64String(file.DataBase64));
                Assert.Equal("123456789", window.Model.Draft);
                Assert.Equal("345", input.SelectedText);
                Assert.True(input.IsFocused);
            }
            Assert.Equal(2, window.Model.Attachments.Select(f => f.Name).Distinct().Count());
            Assert.Empty(host.Store.Runs());
            Assert.Empty(host.Store.History(window.Model.Chat!.Id));
        });
    }

    [AvaloniaFact]
    public async Task ComposerPasteRespectsByteAndCountLimitsAndEscapeCancelAndWindowClose()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var (page, input) = await PasteEditor(window, host);
            input.SelectAll();
            var dialog = await OpenPasteDialog(window, input, new string('字', ToolMedia.FileLimit / 3 + 1));
            Assert.False(Element<Button>(dialog, "PasteAttach").IsEnabled);
            Assert.True(Element<Button>(dialog, "PasteInsert").IsEnabled);
            dialog.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            await page.PendingPaste.WaitAsync(TimeSpan.FromSeconds(4));
            var files = window.Model.Attachments;
            for (int i = 0; i < 10; i++) files.Add(new($"item-{i}.md", "text/markdown", "eA=="));
            dialog = await OpenPasteDialog(window, input, LongClipboardText);
            Assert.False(Element<Button>(dialog, "PasteAttach").IsEnabled);
            await FinishPaste(page, dialog, "PasteCancel");
            Assert.Equal(10, files.Count);
            files.Clear();
            var payload = Convert.ToBase64String(new byte[ToolMedia.FileLimit]);
            for (int i = 0; i < 4; i++) files.Add(new($"item-{i}.md", "text/markdown", payload));
            dialog = await OpenPasteDialog(window, input, LongClipboardText);
            Assert.False(Element<Button>(dialog, "PasteAttach").IsEnabled);
            dialog.Close();
            await page.PendingPaste.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.Equal(4, files.Count);
            Assert.Equal("123456789", input.SelectedText);
            Assert.Equal("123456789", window.Model.Draft);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ComposerPasteCancelsDelayedClipboardReadsOnEditsFocusOrScopeChanges()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var (page, input) = await PasteEditor(window, host);
            var model = window.Model;
            var chat = model.Chat!;
            var other = host.CreateChat("default", "Other");
            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().Single();
            foreach (var change in new Action[]
            {
                () => { model.Draft = "edit"; model.Draft = "123456789"; },
                () => { input.SelectAll(); input.ClearSelection(); },
                () => { input.IsReadOnly = true; input.IsReadOnly = false; },
                () => { input.IsEnabled = false; input.IsEnabled = true; },
                () => { presenter.PreeditText = "拼"; presenter.PreeditText = ""; },
                () => { Element<Button>(window, "ToggleTools").Focus(); input.Focus(); },
                () => { model.Navigate("Settings"); model.Navigate("Chat"); },
                () => { model.SelectChat(other); model.SelectChat(chat); }
            })
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                input.Focus();
                var response = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
                CancellationToken cancel = default;
                page.ReadPasteText = (_, token) => { cancel = token; return response.Task; };
                input.Paste();
                var pending = page.PendingPaste;
                Assert.False(pending.IsCompleted);
                change();
                Assert.True(cancel.IsCancellationRequested);
                await pending.WaitAsync(TimeSpan.FromSeconds(4));
                response.SetResult("late paste");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal("123456789", model.Draft);
                Assert.Empty(model.Attachments);
                Assert.Empty(window.OwnedWindows);
            }
        });
    }

    [AvaloniaFact]
    public async Task ComposerPasteInvalidatesOpenChoicesEvenAfterNavigatingBack()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var (page, input) = await PasteEditor(window, host);
            var model = window.Model;
            var first = model.Chat!;
            var other = host.CreateChat("default", "Second");
            host.Store.CreateAgent(model.Agent with { Id = "another", Name = "Another" });
            foreach (var change in new Action[]
            {
                () => { model.Navigate("Settings"); model.Navigate("Chat"); },
                () => { model.SelectChat(other); model.Draft = "other draft"; model.SelectChat(first); },
                () => { model.SelectAgent("another"); model.SelectChat(first); },
                () => { input.IsReadOnly = true; input.IsReadOnly = false; },
                () => { input.SelectAll(); input.ClearSelection(); },
                () => { model.Attachments.Add(new("existing.md", "text/markdown", "YQ==")); model.Attachments.Clear(); },
                () => model.Draft = "new draft"
            })
            {
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                input.Focus();
                var dialog = await OpenPasteDialog(window, input, LongClipboardText);
                change();
                var expected = model.Draft;
                await page.PendingPaste.WaitAsync(TimeSpan.FromSeconds(4));
                Assert.False(dialog.IsVisible);
                Assert.Equal(expected, model.Draft);
                Assert.Empty(model.Attachments);
            }
            Assert.Equal("new draft", model.Draft);
            model.SelectChat(other);
            Assert.Equal("other draft", model.Draft);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ComposerPasteSkipsFilesInvalidInputReadOnlyFieldsAndActiveComposition()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var (page, input) = await PasteEditor(window, host);
            var data = new DataTransfer();
            bool requestedFile = false;
            var mixed = DataTransferItem.CreateText(LongClipboardText);
            mixed.Set(DataFormat.File, () => { requestedFile = true; throw new InvalidOperationException(); });
            data.Add(mixed);
            await window.Clipboard!.SetDataAsync(data);
            input.Paste();
            await page.PendingPaste.WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(requestedFile);
            int reads = 0;
            page.ReadPasteText = (_, _) => { reads++; return Task.FromResult<string?>("content"); };
            input.IsReadOnly = true;
            input.Paste();
            input.IsReadOnly = false;
            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().Single();
            presenter.PreeditText = "拼";
            input.Paste();
            Assert.Equal("拼", presenter.PreeditText);
            presenter.PreeditText = "";
            Assert.Equal(0, reads);
            foreach (var invalid in new[] { null, "", "a\0b", "\ud800" })
            {
                page.ReadPasteText = (_, _) => Task.FromResult(invalid);
                input.Paste();
                await page.PendingPaste;
            }
            page.ReadPasteText = (_, _) => Task.FromException<string?>(new IOException("private clipboard"));
            input.Paste();
            await page.PendingPaste;
            Assert.Equal(Loc.Get("Paste.Failed"), window.Model.Notice);
            Assert.Equal("123456789", input.Text);
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(window.Model.Attachments);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ComposerPasteOffersLocalizedActionsInEveryLanguage()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                var (page, input) = await PasteEditor(window, host, "");
                var names = new HashSet<string>();
                foreach (var language in Loc.Languages)
                {
                    app.SetLanguage(language.Code);
                    var dialog = await OpenPasteDialog(window, input, new string('x', 10_001));
                    Assert.Equal(Loc.Get("Paste.Title"), dialog.Title);
                    Assert.True(names.Add(dialog.Title!));
                    foreach (var action in new[] { "Insert", "Attach", "Cancel" })
                        Assert.Equal(Loc.Get("Paste." + action), AutomationProperties.GetName(Element<Button>(dialog, "Paste" + action)));
                    await FinishPaste(page, dialog, "PasteCancel");
                }
                Assert.Equal(7, names.Count);
                Assert.Empty(window.Model.Draft);
            });
        }
        finally { app.SetLanguage(original); }
    }
}
