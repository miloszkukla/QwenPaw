using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private sealed class FollowUpLoop : IAgentLoop
    {
        public ConcurrentQueue<TurnRequest> Requests { get; } = new();
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (request.RefreshContext != null) await request.RefreshContext(false, cancellationToken);
            Requests.Enqueue(request);
            yield return new(TurnEventKind.Text, "The collection contains");
            await Release.Task.WaitAsync(cancellationToken);
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "The collection contains three maps."));
        }
    }

    private static async Task StartQueueAsync(ShellModel model, FollowUpLoop loop)
    {
        model.ChooseProviderCommand.Execute(model.Host.Provider("codex"));
        model.Draft = "Summarize the map collection.";
        await model.SendCommand.ExecuteAsync(null);
        Assert.True(model.Busy, model.Notice);
        await UntilAsync(() => model.Busy && !loop.Requests.IsEmpty);
        model.Draft = "Which map is the oldest?";
        Assert.True(model.ShowQueue);
        model.QueueMessageCommand.Execute(null);
        Assert.Empty(model.Draft);
        Assert.Single(model.FollowUps);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FollowUpQueuePreservesOrderModeAndUnrelatedComposerState(bool plain)
    {
        var loop = new FollowUpLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            if (plain) model.ToggleToolsCommand.Execute(null);
            await StartQueueAsync(model, loop);
            var chat = model.Chat!;
            var input = Element<TextBox>(window, "ComposerInput");
            input.Focus();
            window.KeyTextInput("List the maps by date.");
            Assert.True(Element<Button>(window, "QueueMessage").IsEffectivelyVisible);
            Assert.Contains(OperatingSystem.IsMacOS() ? "⌘+Enter" : "Ctrl+Enter", model.ComposerHint);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Single(model.FollowUps);
            Assert.Equal("List the maps by date.", model.Draft);
            var command = OperatingSystem.IsMacOS() ? RawInputModifiers.Meta : RawInputModifiers.Control;
            window.KeyPressQwerty(PhysicalKey.Enter, command);
            window.KeyReleaseQwerty(PhysicalKey.Enter, command);
            Assert.Equal(2, model.FollowUps.Count);
            Assert.Empty(model.Draft);
            var first = model.FollowUps[0];
            Assert.False(first.CanMoveEarlier);
            Assert.True(first.CanMoveLater);
            model.LaterFollowUpCommand.Execute(first);
            Assert.Same(first, model.FollowUps[1]);
            Assert.True(first.CanMoveEarlier);
            Assert.False(first.CanMoveLater);
            model.EarlierFollowUpCommand.Execute(first);
            Assert.Same(first, model.FollowUps[0]);
            model.Draft = "Remove this item";
            model.QueueMessageCommand.Execute(null);
            model.RemoveFollowUpCommand.Execute(model.FollowUps[2]);
            model.Draft = "Keep this private draft.";
            if (!plain) await DrawAsync(window, "chat-follow-ups");
            var unsent = new Attachment("draft.md", "text/markdown", "YQ==");
            model.Attachments.Add(unsent);
            Assert.False(model.ShowQueue);
            Assert.Single(host.Store.History(chat.Id), m => m.IsRequest);
            loop.Release.SetResult();
            await UntilAsync(() => !model.Busy);
            Assert.False(model.Error, model.Notice);
            Assert.Empty(model.FollowUps);
            Assert.Equal("Keep this private draft.", model.Draft);
            Assert.Same(unsent, Assert.Single(model.Attachments));
            var sent = host.Store.History(chat.Id).Where(m => m.IsRequest).ToList();
            Assert.Equal(["Summarize the map collection.", "Which map is the oldest?", "List the maps by date."],
                sent.Select(m => m.Text));
            Assert.All(sent, row => Assert.Null(row.Attachments));
            Assert.Equal(3, loop.Requests.Count);
            foreach (var request in loop.Requests.Skip(1))
            {
                if (plain) Assert.Empty(request.Tools);
                else Assert.Equal("recall_history", Assert.Single(request.Tools).Name);
            }
        }, loop);
    }

    [AvaloniaTheory]
    [InlineData("chat")]
    [InlineData("page")]
    [InlineData("pause")]
    [InlineData("stop")]
    [InlineData("fault")]
    [InlineData("settings")]
    [InlineData("minimize")]
    public async Task FollowUpQueueKeepsUnsentTextForOwnerReview(string action)
    {
        var loop = new FollowUpLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            await StartQueueAsync(model, loop);
            var chat = model.Chat!;
            var item = Assert.Single(model.FollowUps);
            switch (action)
            {
                case "chat":
                    model.NewChat();
                    Assert.Empty(model.FollowUps);
                    model.EditFollowUpCommand.Execute(item);
                    Assert.Empty(model.Draft);
                    model.SelectChat(chat);
                    break;
                case "page":
                    model.Navigate("Inbox");
                    model.Navigate("Chat");
                    break;
                case "pause":
                    model.PauseQueueCommand.Execute(null);
                    break;
                case "stop":
                    model.StopCommand.Execute(null);
                    break;
                case "fault":
                    loop.Release.SetException(new IOException("Interrupted reply"));
                    break;
                case "settings":
                    host.SaveAgent(model.Agent with { ToolsEnabled = false });
                    break;
                case "minimize":
                    window.WindowState = WindowState.Minimized;
                    window.WindowState = WindowState.Normal;
                    break;
            }
            if (action is not ("fault" or "stop")) loop.Release.SetResult();
            await UntilAsync(() => !model.Busy);
            Assert.True(model.QueuePaused);
            Assert.Single(loop.Requests);
            Assert.Single(host.Store.History(chat.Id), m => m.IsRequest);
            Assert.Same(item, Assert.Single(model.FollowUps));
            model.Draft = "Another draft";
            model.EditFollowUpCommand.Execute(item);
            Assert.Equal("Another draft", model.Draft);
            Assert.Same(item, Assert.Single(model.FollowUps));
            model.Draft = "";
            model.EditFollowUpCommand.Execute(item);
            Assert.Empty(model.FollowUps);
            Assert.Equal(item.Text, model.Draft);
            Assert.True(model.ScrollOnly || model.PlainChat);
            Assert.Single(loop.Requests);
        }, loop);
    }

    [AvaloniaFact]
    public async Task FollowUpQueueRejectsCommandsAndEnforcesCountAndLengthWithoutLosingText()
    {
        var loop = new FollowUpLoop();
        await WithWindowAsync(async (window, _) =>
        {
            var model = window.Model;
            await StartQueueAsync(model, loop);
            foreach (var text in new[] { "   /clear --confirm", "//advisor on", new string('a', 16385) })
            {
                model.Draft = text;
                model.QueueMessageCommand.Execute(null);
                Assert.Equal(text, model.Draft);
                Assert.Single(model.FollowUps);
            }
            for (var i = 1; i < 50; i++)
            {
                model.Draft = $"Question {i}";
                model.QueueMessageCommand.Execute(null);
            }
            model.Draft = "One beyond the queue limit";
            model.QueueMessageCommand.Execute(null);
            Assert.Equal("One beyond the queue limit", model.Draft);
            Assert.Equal(50, model.FollowUps.Count);
            model.StopCommand.Execute(null);
            await UntilAsync(() => !model.Busy);
            Assert.True(model.QueuePaused);
            Assert.Single(loop.Requests);
        }, loop);
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FollowUpQueueStopsBeforeQuitReviewAndSurvivesCancellingIt(bool menu)
    {
        var loop = new FollowUpLoop();
        await WithWindowAsync(async (window, host) =>
        {
            using var tray = new DesktopTray(window);
            host.Store.SetSetting(DesktopTray.Setting, "Quit");
            var model = window.Model;
            await StartQueueAsync(model, loop);
            if (menu) tray.RequestQuit();
            else Assert.True(tray.RequestClose(WindowCloseReason.WindowClosing, false));
            Assert.True(model.QueuePaused);
            loop.Release.SetResult();
            await UntilAsync(() => !model.Busy && window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            Assert.Contains(dialog.GetVisualDescendants().OfType<SelectableTextBlock>(), t =>
                t.Text?.Contains(Loc.Format("FollowUp.Discard", 1)) == true);
            dialog.Close(false);
            await UntilAsync(() => window.OwnedWindows.Count == 0);
            Assert.True(window.IsVisible);
            Assert.True(model.QueuePaused);
            Assert.Single(model.FollowUps);
            Assert.Single(loop.Requests);
        }, loop);
    }
}
