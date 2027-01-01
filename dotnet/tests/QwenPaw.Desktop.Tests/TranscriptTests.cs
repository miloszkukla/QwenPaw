using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task<ScrollViewer> ArrangeConversation(MainWindow window, PawHost host, int turns)
    {
        window.Width = 1240;
        window.Height = 820;
        var chat = host.CreateChat("default", "June map exhibit", "codex");
        for (int i = 0; i < turns; i++)
        {
            host.Store.Append(chat.Id, new(Role.User,
                $"Write label {i} for a map exhibit about how sailors used the stars. Leave out the shelf code."));
            host.Store.Append(chat.Id, new(Role.Assistant,
                "Sailors used the North Star to find north at sea.\nIts height above the horizon helped them estimate their latitude."));
        }
        window.Model.SelectChat(chat);
        await ArrangeTranscript(window);
        return Element<ListBox>(window, "Transcript").GetVisualDescendants().OfType<ScrollViewer>().First();
    }

    private static async Task ArrangeTranscript(MainWindow window)
    {
        for (int i = 0; i < 3; i++)
        {
            window.UpdateLayout();
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        }
    }

    private static double Remaining(ScrollViewer scroll) =>
        scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y;

    [AvaloniaFact]
    public async Task TranscriptFollowsReplyWhenInspectorAndComposerChangeSize()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var scroll = await ArrangeConversation(window, host, 3);
            Assert.InRange(Remaining(scroll), -1, 1);
            window.Model.ToggleContextCommand.Execute(null);
            window.Model.Draft = "A longer\nrequest\nfor the June map exhibit.\nWhat is the code?";
            await ArrangeTranscript(window);
            Assert.True(scroll.Offset.Y > 0);
            Assert.InRange(Remaining(scroll), -1, 1);
            await window.Model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !window.Model.Busy);
            await ArrangeTranscript(window);
            Assert.Contains("Ready for review", window.Model.Messages.Last().Content);
            Assert.InRange(Remaining(scroll), -1, 1);
            var item = Element<ListBox>(window, "Transcript").ContainerFromIndex(window.Model.Messages.Count - 1);
            Assert.NotNull(item);
            var bottom = item.TranslatePoint(new Point(0, item.Bounds.Height), scroll);
            Assert.NotNull(bottom);
            Assert.InRange(bottom.Value.Y, scroll.Bounds.Height - 2, scroll.Bounds.Height + 2);
        });
    }

    [AvaloniaFact]
    public async Task TranscriptPreservesScrollbackUntilReaderReturnsToLatest()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var scroll = await ArrangeConversation(window, host, 20);
            var page = window.GetVisualDescendants().OfType<ChatPage>().Single();
            Assert.InRange(Remaining(scroll), -1, 1);
            var point = scroll.TranslatePoint(new Point(scroll.Bounds.Width / 2, scroll.Bounds.Height / 2), window)!.Value;
            window.MouseWheel(point, new Vector(0, 5));
            await ArrangeTranscript(window);
            Assert.True(Remaining(scroll) > 40);
            window.Model.Messages.Add(new(new(Role.Assistant, "Another update"), window.Model));
            page.ScrollToLatest(false);
            window.Model.ToggleContextCommand.Execute(null);
            await ArrangeTranscript(window);
            Assert.True(Remaining(scroll) > 40);
            page.ScrollToLatest(true);
            await ArrangeTranscript(window);
            Assert.InRange(Remaining(scroll), -1, 1);
        });
    }
}
