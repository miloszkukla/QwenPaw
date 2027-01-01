using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<(ChatPage Page, TextBox Input)> OpenComposerAsync(MainWindow window, ChatSpec chat, string draft)
    {
        window.Model.SelectChat(chat);
        window.Model.Draft = draft;
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        window.UpdateLayout();
        var input = Element<TextBox>(window, "ComposerInput");
        input.Focus();
        input.CaretIndex = draft.Length;
        input.ClearSelection();
        return (input.FindAncestorOfType<ChatPage>()!, input);
    }

    private static Task HistoryArrow(MainWindow window, ChatPage page, bool older = true,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var key = older ? PhysicalKey.ArrowUp : PhysicalKey.ArrowDown;
        window.KeyPressQwerty(key, modifiers);
        window.KeyReleaseQwerty(key, modifiers);
        return page.PendingRecall;
    }

    [AvaloniaFact]
    public async Task ComposerHistoryPagesUserRequestsBothWaysAndRestoresTheExactDraft()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Prompt recall", "codex");
            string[] prompts = [.. Enumerable.Range(1, 23).Select(i => $"Prompt {i}"), "repeat", "repeat"];
            foreach (var prompt in prompts)
            {
                host.Store.Append(chat.Id, new(Role.User, prompt));
                host.Store.Append(chat.Id, new(Role.Assistant, "Reply to " + prompt));
            }
            host.Store.Append(chat.Id, new(Role.User, "automatic") { ContextTag = "auto_continue" });
            host.Store.Append(chat.Id, new(Role.User, " \t", Attachments: [new("file", "text/plain", "eA==")]));
            host.Store.Append(chat.Id, new(Role.Tool, "tool results"));
            host.Store.Append(chat.Id, new(Role.User, "partial", IsPartial: true));
            const string draft = "   unsent draft  ";
            var (page, input) = await OpenComposerAsync(window, chat, draft);
            var file = new Attachment("draft.txt", "text/plain", "YQ==");
            window.Model.Attachments.Add(file);
            var before = host.Store.History(chat.Id).Select(x => (x.Id, x.Text)).ToArray();
            var reads = new List<(long Before, long After)>();
            page.ReadPrompts = async (store, scope, upper, lower, token) =>
            {
                reads.Add((upper, lower));
                var rows = await ComposerHistory.ReadAsync(store, scope, upper, lower, token);
                Assert.InRange(rows.Length, 0, ComposerHistory.PageSize);
                return rows;
            };
            foreach (var text in prompts.Reverse())
            {
                await HistoryArrow(window, page);
                Assert.Equal(text, input.Text);
                Assert.Equal(text, window.Model.Draft);
                Assert.Equal(text.Length, input.CaretIndex);
                Assert.Equal(input.SelectionStart, input.SelectionEnd);
            }
            Assert.Equal(2, reads.Count);
            Assert.True(reads[1].Before < reads[0].Before);
            await HistoryArrow(window, page);
            Assert.Equal(prompts[0], window.Model.Draft);
            foreach (var text in prompts.Skip(1).Append(draft))
            {
                await HistoryArrow(window, page, false);
                Assert.Equal(text, input.Text);
            }
            Assert.Contains(reads, r => r.After > 0);
            Assert.Equal(draft, window.Model.Draft);
            Assert.Same(file, Assert.Single(window.Model.Attachments));
            Assert.Equal(before, host.Store.History(chat.Id).Select(x => (x.Id, x.Text)).ToArray());
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ComposerHistoryAcceptsAnEmptyDraftAndKeepsSubsequentEdits()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Editable");
            host.Store.Append(chat.Id, new(Role.User, "original"));
            var (page, input) = await OpenComposerAsync(window, chat, "");
            await HistoryArrow(window, page);
            Assert.Equal("original", input.Text);
            await HistoryArrow(window, page, false);
            Assert.Empty(window.Model.Draft);
            Assert.Equal(0, input.CaretIndex);
            await HistoryArrow(window, page);
            window.KeyTextInput(" plus an edit");
            await HistoryArrow(window, page, false);
            Assert.Equal("original plus an edit", window.Model.Draft);
            await HistoryArrow(window, page);
            Assert.Equal("original", input.Text);
            await HistoryArrow(window, page, false);
            Assert.Equal("original plus an edit", input.Text);
            Assert.Equal("original", Assert.Single(host.Store.History(chat.Id)).Text);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ComposerHistoryRespectsLogicalAndWrappedLinesAndRecallsTheFullText()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Lines", "codex");
            string prompt = "first\n    second\n" + new string('z', 900) + "\nlast  ";
            host.Store.Append(chat.Id, new(Role.User, "older"));
            host.Store.Append(chat.Id, new(Role.User, prompt));
            const string draft = "first\nsecond\nthird";
            var (page, input) = await OpenComposerAsync(window, chat, draft);
            int reads = 0;
            page.ReadPrompts = (store, scope, upper, lower, token) =>
            {
                reads++;
                return ComposerHistory.ReadAsync(store, scope, upper, lower, token);
            };
            await HistoryArrow(window, page);
            Assert.InRange(input.CaretIndex, 6, 12);
            Assert.Equal(draft, input.Text);
            Assert.Equal(0, reads);
            input.CaretIndex = 3;
            await HistoryArrow(window, page);
            Assert.Equal(prompt, input.Text);
            Assert.Equal(prompt.Length, input.CaretIndex);
            input.CaretIndex = 1;
            await HistoryArrow(window, page, false);
            Assert.Equal(prompt, input.Text);
            Assert.True(input.CaretIndex > 1);
            input.CaretIndex = prompt.Length;
            await HistoryArrow(window, page, false);
            Assert.Equal(draft, input.Text);
            var wrapped = new string('w', 600);
            window.Model.Draft = wrapped;
            window.UpdateLayout();
            input.CaretIndex = 320;
            await HistoryArrow(window, page);
            Assert.Equal(wrapped, input.Text);
            Assert.True(input.CaretIndex < 320);
            Assert.Equal(1, reads);
        });
    }

    [AvaloniaFact]
    public async Task ComposerHistoryDoesNotInterceptSelectionSlashModifiersOrPreedit()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Native editing", "codex");
            host.Store.Append(chat.Id, new(Role.User, "stored"));
            var (page, input) = await OpenComposerAsync(window, chat, "/goal keep this");
            int reads = 0;
            page.ReadPrompts = (_, _, _, _, _) =>
            {
                reads++;
                return Task.FromResult<ComposerHistory.Prompt[]>([]);
            };
            await HistoryArrow(window, page);
            Assert.Equal("/goal keep this", input.Text);
            window.Model.Draft = "editing";
            input.SelectAll();
            await HistoryArrow(window, page);
            input.ClearSelection();
            await HistoryArrow(window, page, false);
            foreach (var modifier in new[] { RawInputModifiers.Control, RawInputModifiers.Alt,
                RawInputModifiers.Meta, RawInputModifiers.Shift })
            {
                input.CaretIndex = 2;
                input.ClearSelection();
                await HistoryArrow(window, page, modifiers: modifier);
            }
            input.ClearSelection();
            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().Single();
            presenter.PreeditText = "拼";
            await HistoryArrow(window, page);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Empty(host.Store.Runs());
            Assert.Equal("editing", window.Model.Draft);
            Assert.Equal(0, reads);
            presenter.PreeditText = "";
            window.Model.Draft = "editable";
            await HistoryArrow(window, page);
            Assert.Equal(1, reads);
            Assert.Equal("editable", input.Text);
        });
    }

    [AvaloniaFact]
    public async Task ComposerHistoryDropsStaleReadsAfterTypingSelectionCompositionOrFocusChanges()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Delayed prompt", "codex");
            var (page, input) = await OpenComposerAsync(window, chat, "draft");
            var presenter = input.GetVisualDescendants().OfType<TextPresenter>().Single();
            foreach (var change in new Action[]
            {
                () => { window.KeyTextInput("X"); window.Model.Draft = "draft"; },
                () => { input.SelectAll(); input.ClearSelection(); },
                () => { presenter.PreeditText = "字"; presenter.PreeditText = ""; },
                () => { Element<Button>(window, "ToggleTools").Focus(); input.Focus(); }
            })
            {
                var response = new TaskCompletionSource<ComposerHistory.Prompt[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                CancellationToken cancel = default;
                int reads = 0;
                page.ReadPrompts = (_, _, _, _, token) => { cancel = token; reads++; return response.Task; };
                var pending = HistoryArrow(window, page);
                Assert.False(pending.IsCompleted);
                Assert.Same(pending, HistoryArrow(window, page));
                Assert.Equal(1, reads);
                change();
                Assert.True(cancel.IsCancellationRequested);
                await pending.WaitAsync(TimeSpan.FromSeconds(2));
                response.SetResult([new(1, "late text")]);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.Equal("draft", window.Model.Draft);
            }
        });
    }

    [AvaloniaFact]
    public async Task ComposerHistoryDoesNotCrossPagesChatsAgentsOrNonLocalSessions()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var chat = host.CreateChat("default", "First", "codex");
            var other = host.CreateChat("default", "Second", "codex");
            host.Store.Append(chat.Id, new(Role.User, "first prompt"));
            host.Store.Append(other.Id, new(Role.User, "second prompt"));
            var (page, input) = await OpenComposerAsync(window, chat, "first draft");
            var response = new TaskCompletionSource<ComposerHistory.Prompt[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken cancel = default;
            page.ReadPrompts = (_, _, _, _, token) => { cancel = token; return response.Task; };
            var pending = HistoryArrow(window, page);
            model.Navigate("Settings");
            Assert.True(cancel.IsCancellationRequested);
            model.Navigate("Chat");
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            response.SetResult([new(1, "wrong draft")]);
            await pending;
            Assert.Equal("first draft", model.Draft);
            response = new(TaskCreationOptions.RunContinuationsAsynchronously);
            pending = HistoryArrow(window, page);
            Assert.False(pending.IsCompleted);
            await OpenComposerAsync(window, other, "second draft");
            Assert.True(cancel.IsCancellationRequested);
            response.SetResult([new(1, "late prompt")]);
            await pending;
            Assert.Equal("second draft", model.Draft);
            page.ReadPrompts = ComposerHistory.ReadAsync;
            await HistoryArrow(window, page);
            Assert.Equal("second prompt", input.Text);
            await HistoryArrow(window, page, false);
            Assert.Equal("second draft", input.Text);
            model.SelectChat(chat);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("first draft", input.Text);
            host.Store.CreateAgent(model.Agent with { Id = "other", Name = "Other" });
            response = new(TaskCreationOptions.RunContinuationsAsynchronously);
            page.ReadPrompts = (_, _, _, _, token) => { cancel = token; return response.Task; };
            pending = HistoryArrow(window, page);
            Assert.False(pending.IsCompleted);
            model.SelectAgent("other");
            Assert.True(cancel.IsCancellationRequested);
            response.SetResult([new(1, "first agent's prompt")]);
            await pending;
            Assert.Empty(model.Draft);
            var remote = ChatSpec.Create("other", "Not local", userId: "visitor", channel: "telegram");
            host.Store.SaveChat(remote);
            host.Store.Append(remote.Id, new(Role.User, "inbound"));
            await OpenComposerAsync(window, remote, "untouched");
            page.ReadPrompts = ComposerHistory.ReadAsync;
            await HistoryArrow(window, page);
            Assert.Equal("untouched", input.Text);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ComposerHistoryRetriesFailuresAndBoundsBlankReadsAndConcurrentAppends()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Retry", "codex");
            host.Store.Append(chat.Id, new(Role.User, "original"));
            for (int i = 0; i < 100; i++) host.Store.Append(chat.Id, new(Role.User, ""));
            var (page, input) = await OpenComposerAsync(window, chat, "draft");
            int attempts = 0;
            page.ReadPrompts = (store, scope, upper, lower, token) => ++attempts == 1
                ? Task.FromException<ComposerHistory.Prompt[]>(new IOException("temporary"))
                : ComposerHistory.ReadAsync(store, scope, upper, lower, token);
            await HistoryArrow(window, page);
            Assert.Equal("draft", input.Text);
            await HistoryArrow(window, page);
            Assert.Equal(6, attempts);
            Assert.Equal("draft", input.Text);
            await HistoryArrow(window, page);
            Assert.Equal("original", input.Text);
            host.Store.Append(chat.Id, new(Role.User, "appended later"));
            await HistoryArrow(window, page, false);
            await HistoryArrow(window, page, false);
            Assert.Equal("draft", input.Text);
            await HistoryArrow(window, page);
            Assert.Equal("appended later", input.Text);
        });
    }
}
