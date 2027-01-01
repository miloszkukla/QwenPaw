using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private const string QuoteExample = "First **answer** paragraph.\n\nSecond paragraph.\n\n" +
        "```python\nif ready:\n    run()\n\n    finish()\n```\n\nNext example.";

    private static async Task<SelectableTextBlock[]> QuoteReplyAsync(MainWindow window, PawHost host, string? reasoning = null)
    {
        var chat = host.CreateChat("default", "A follow-up", "codex");
        host.Store.Append(chat.Id, new(Role.User, "Show me an example"));
        host.Store.Append(chat.Id, new(Role.Assistant, QuoteExample, Reasoning: reasoning));
        window.Model.SelectChat(chat);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        window.UpdateLayout();
        var body = window.GetVisualDescendants().OfType<MessageMarkdown>().Single(m => m.IsEffectivelyVisible);
        var text = body.GetVisualDescendants().OfType<SelectableTextBlock>().ToArray();
        Assert.Equal(4, text.Length);
        return text;
    }

    private static Button QuoteButton(SelectableTextBlock source) =>
        source.FindAncestorOfType<MessageView>()!.GetVisualDescendants().OfType<Button>()
            .Single(b => AutomationProperties.GetAutomationId(b) == "QuoteToFollowUp");

    private static void QuoteShortcut(MainWindow window, RawInputModifiers extra = RawInputModifiers.None)
    {
        var keys = RawInputModifiers.Alt | RawInputModifiers.Shift | extra;
        window.KeyPressQwerty(PhysicalKey.Q, keys);
        window.KeyReleaseQwerty(PhysicalKey.Q, keys);
    }

    private static Point QuotePoint(MainWindow window, SelectableTextBlock block, int offset)
    {
        var rect = block.TextLayout.HitTestTextPosition(offset);
        return block.TranslatePoint(new Point(rect.Left + 0.1, rect.Center.Y), window)!.Value;
    }

    [Theory]
    [InlineData("", "a\r\n\tb\r  c\n", "> a\n> \tb\n>   c\n> \n\n")]
    [InlineData("  keep  ", "  code  ", "  keep  \n\n>   code  \n\n")]
    [InlineData("draft\n\n", "a\n\nb", "draft\n\n> a\n> \n> b\n\n")]
    public void QuoteFormattingPreservesWhitespace(string draft, string selection, string expected) =>
        Assert.Equal(expected, MessageView.AppendQuote(draft, selection));

    [AvaloniaFact]
    public async Task QuoteButtonAppendsActualSelectionToLatestDraftAndFocusesComposer()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var blocks = await QuoteReplyAsync(window, host);
            var first = blocks[0];
            var button = QuoteButton(first);
            Assert.False(button.IsVisible);
            var start = QuotePoint(window, first, 6);
            var end = QuotePoint(window, first, 12);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.Equal("answer", first.SelectedText);
            Assert.True(button.IsVisible);
            Assert.Equal("Quote to follow-up", AutomationProperties.GetName(button));
            Assert.Equal("Alt+Shift+Q", AutomationProperties.GetAcceleratorKey(button));
            window.Model.Draft = "Keep the latest edit";
            await DrawAsync(window, "quote-selection");
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseMove(point);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var composer = Element<TextBox>(window, "ComposerInput");
            Assert.Equal("Keep the latest edit\n\n> answer\n\n", window.Model.Draft);
            Assert.Equal(window.Model.Draft, composer.Text);
            Assert.True(composer.IsFocused);
            Assert.Equal(window.Model.Draft.Length, composer.CaretIndex);
            Assert.False(button.IsVisible);
            blocks[1].Focus();
            blocks[1].SelectAll();
            QuoteShortcut(window);
            Assert.Equal("Keep the latest edit\n\n> answer\n\n> Second paragraph.\n\n", window.Model.Draft);
            Assert.Empty(host.Store.Runs());
            Assert.Equal(2, host.Store.History(window.Model.Chat!.Id).Count);
            window.MouseMove(new Point(310, 104));
            await DrawAsync(window, "quote-follow-up");
        });
    }

    [AvaloniaFact]
    public async Task QuoteShortcutPreservesCodeAndEscapeDoesNotCloseTheInspector()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var code = (await QuoteReplyAsync(window, host))[2];
            window.Model.ToggleContextCommand.Execute(null);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var button = QuoteButton(code);
            code.Focus();
            code.SelectAll();
            Assert.True(button.IsVisible);
            window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Escape, RawInputModifiers.None);
            Assert.False(button.IsVisible);
            Assert.True(window.Model.InspectorOpen);
            QuoteShortcut(window);
            Assert.Empty(window.Model.Draft);
            code.ClearSelection();
            code.SelectAll();
            QuoteShortcut(window, RawInputModifiers.Control);
            QuoteShortcut(window, RawInputModifiers.Meta);
            Assert.Empty(window.Model.Draft);
            Assert.True(button.IsVisible);
            QuoteShortcut(window);
            Assert.Equal("> if ready:\n>     run()\n> \n>     finish()\n\n", window.Model.Draft);
            Assert.False(button.IsVisible);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task QuoteDragAcrossProseAndCodeUsesOnlyReplyText()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var blocks = await QuoteReplyAsync(window, host);
            var start = QuotePoint(window, blocks[0], 6);
            var end = QuotePoint(window, blocks[2], 19);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            Assert.False(QuoteButton(blocks[0]).IsVisible);
            window.MouseUp(end, MouseButton.Left);
            Assert.True(QuoteButton(blocks[0]).IsVisible);
            QuoteShortcut(window);
            Assert.Equal("> answer paragraph.\n> \n> Second paragraph.\n> \n> if ready:\n>     run()\n\n", window.Model.Draft);
        });
    }

    [AvaloniaFact]
    public async Task QuoteReverseDragKeepsDocumentOrderAndRejectsCrossMessageSelections()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var blocks = await QuoteReplyAsync(window, host);
            var first = blocks[0];
            var button = QuoteButton(first);
            var start = QuotePoint(window, blocks[2], 19);
            var end = QuotePoint(window, first, 6);
            window.MouseDown(start, MouseButton.Left);
            Assert.Same(blocks[2], window.InputHitTest(start));
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.True(button.IsVisible);
            QuoteShortcut(window);
            const string draft = "> answer paragraph.\n> \n> Second paragraph.\n> \n> if ready:\n>     run()\n\n";
            Assert.Equal(draft, window.Model.Draft);
            Assert.All(blocks, b => Assert.Empty(b.SelectedText));
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var user = window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(x => x.IsEffectivelyVisible && x.Text == "Show me an example");
            start = QuotePoint(window, first, 8);
            end = QuotePoint(window, user, 6);
            window.MouseDown(start, MouseButton.Left);
            window.MouseMove(end, RawInputModifiers.LeftMouseButton);
            window.MouseUp(end, MouseButton.Left);
            Assert.False(button.IsVisible);
            QuoteShortcut(window);
            Assert.Equal(draft, window.Model.Draft);
        });
    }

    [AvaloniaFact]
    public async Task QuoteActionUsesAllSevenLanguagesAndRequiresAnEditableChat()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                var text = (await QuoteReplyAsync(window, host))[0];
                var button = QuoteButton(text);
                var model = window.Model;
                var chat = model.Chat!;
                text.Focus();
                text.SelectAll();
                var labels = new HashSet<string?>();
                foreach (var language in Loc.Languages)
                {
                    app.SetLanguage(language.Code);
                    window.UpdateLayout();
                    string name = Loc.Get("Quote.FollowUp");
                    Assert.Equal(name, AutomationProperties.GetName(button));
                    Assert.Contains(button.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == name);
                    labels.Add(name);
                }
                Assert.Equal(7, labels.Count);
                await model.ArchiveCommand.ExecuteAsync(null);
                model.ShowArchived = true;
                model.SelectChat(host.Chat(chat.Id));
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                Assert.False(model.HasComposer);
                var reply = window.GetVisualDescendants().OfType<MessageMarkdown>().Single(x => x.IsEffectivelyVisible);
                var source = reply.GetVisualDescendants().OfType<SelectableTextBlock>().First();
                source.Focus();
                source.SelectAll();
                Assert.False(QuoteButton(source).IsVisible);
                QuoteShortcut(window);
                Assert.Empty(model.Draft);
            });
        }
        finally { app.SetLanguage(original); }
    }

    [AvaloniaFact]
    public async Task QuoteLongPressSelectsAWordInTheReply()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var text = (await QuoteReplyAsync(window, host))[0];
            var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            text.AddHandler(InputElement.HoldingEvent, (_, e) =>
            {
                if (e.HoldingState == HoldingState.Started) held.TrySetResult();
            }, RoutingStrategies.Bubble, true);
            var point = QuotePoint(window, text, 8);
            var touch = window.TouchBegin(point, RawInputModifiers.None);
            await held.Task.WaitAsync(TimeSpan.FromSeconds(4));
            window.TouchEnd(touch, point, RawInputModifiers.None);
            Assert.Equal("answer", text.SelectedText);
            Assert.True(QuoteButton(text).IsVisible);
            QuoteShortcut(window);
            Assert.Equal("> answer\n\n", window.Model.Draft);
        });
    }

    [AvaloniaFact]
    public async Task QuoteRejectsNonReplyWhitespaceClearedAndReplacedSelections()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var blocks = await QuoteReplyAsync(window, host, "Private reasoning fixture");
            var first = blocks[0];
            var button = QuoteButton(first);
            var user = window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Single(x => x.IsEffectivelyVisible && x.Text == "Show me an example");
            user.Focus();
            user.SelectAll();
            QuoteShortcut(window);
            Assert.Empty(window.Model.Draft);
            var view = first.FindAncestorOfType<MessageView>()!;
            var reasoning = view.GetVisualDescendants().OfType<Expander>().Single(x => x.IsEffectivelyVisible);
            reasoning.IsExpanded = true;
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            var details = Assert.IsType<SelectableTextBlock>(reasoning.Content);
            details.Focus();
            details.SelectAll();
            Assert.Equal("Private reasoning fixture", details.SelectedText);
            Assert.False(button.IsVisible);
            var code = blocks[2];
            code.Focus();
            code.SelectionStart = 10;
            code.SelectionEnd = 14;
            Assert.Equal("    ", code.SelectedText);
            Assert.False(button.IsVisible);
            code.SelectAll();
            Assert.True(button.IsVisible);
            code.ClearSelection();
            Assert.False(button.IsVisible);
            first.Focus();
            first.SelectAll();
            Assert.True(button.IsVisible);
            first.FindAncestorOfType<MessageMarkdown>()!.Source = "Replacement response.";
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.False(button.IsVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            QuoteShortcut(window);
            Assert.Empty(window.Model.Draft);
        });
    }

    [AvaloniaFact]
    public async Task QuoteFocusedActionRespondsToEnterAndDoesNotSend()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var text = (await QuoteReplyAsync(window, host))[0];
            text.Focus();
            text.SelectAll();
            var button = QuoteButton(text);
            Assert.True(button.Focus(NavigationMethod.Tab));
            Assert.True(button.IsVisible);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("> First answer paragraph.\n\n", window.Model.Draft);
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task QuoteSelectionCannotFollowAnotherConversationOrAgent()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var text = (await QuoteReplyAsync(window, host))[1];
            var model = window.Model;
            var original = model.Chat!;
            var other = host.CreateChat("default", "Different draft");
            var button = QuoteButton(text);
            model.Draft = "First draft";
            text.Focus();
            text.SelectAll();
            Assert.True(button.IsVisible);
            model.SelectChat(other);
            model.Draft = "Second draft";
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            QuoteShortcut(window);
            Assert.Equal("Second draft", model.Draft);
            model.SelectChat(original);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Equal("First draft", model.Draft);
            var message = window.GetVisualDescendants().OfType<MessageMarkdown>().Single(m => m.IsEffectivelyVisible);
            var source = message.GetVisualDescendants().OfType<SelectableTextBlock>().First();
            source.Focus();
            source.SelectAll();
            QuoteShortcut(window);
            Assert.Equal("First draft\n\n> First answer paragraph.\n\n", model.Draft);
            source.Focus();
            source.SelectAll();
            host.Store.CreateAgent(model.Agent with { Id = "other", Name = "Other" });
            model.SelectAgent("other");
            QuoteShortcut(window);
            Assert.Empty(model.Draft);
            model.SelectChat(original);
            Assert.Equal("First draft\n\n> First answer paragraph.\n\n", model.Draft);
            model.SelectChat(other);
            Assert.Equal("Second draft", model.Draft);
            Assert.Empty(host.Store.Runs());
        });
    }
}
