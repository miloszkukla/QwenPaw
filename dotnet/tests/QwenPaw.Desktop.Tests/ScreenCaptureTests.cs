using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.ScreenCapture;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData("decline")]
    [InlineData("cancel")]
    [InlineData("attach")]
    [InlineData("switch")]
    public async Task ScreenCaptureNeedsTwoOwnerGesturesAndNeverSendsOrChangesAnotherDraft(string action)
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var chat = host.CreateChat("default", providerId: "codex");
            model.SelectChat(chat);
            model.Draft = "A private draft";
            var calls = 0;
            var actions = Assert.IsType<WindowActions>(model.Actions);
            actions.CaptureService = new(new ScreenSource(ScreenCaptureScope.X11Screen, _ =>
            {
                Interlocked.Increment(ref calls);
                var pixels = new ScreenPixels(160, 96);
                for (int i = 0; i < pixels.Data.Length; i += 4)
                {
                    pixels.Data[i] = 45;
                    pixels.Data[i + 1] = (byte)(i / 4 % pixels.Width);
                    pixels.Data[i + 2] = 239;
                }
                return pixels;
            }), TimeSpan.FromSeconds(10));
            async Task<Window> DialogAsync(string title)
            {
                Window? Find() => window.OwnedWindows.OfType<Window>().FirstOrDefault(w => w.Title == title);
                await UntilAsync(() => Find() != null);
                return Find()!;
            }
            static void Click(Window owner, string title) =>
                owner.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == title)
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            var command = model.CaptureScreenCommand.ExecuteAsync(null);
            var prompt = await DialogAsync("Capture a screenshot?");
            Assert.Equal(0, calls);
            Assert.Single(prompt.GetVisualDescendants().OfType<CheckBox>()).IsChecked = false;
            Click(prompt, action == "decline" ? "Cancel" : "Capture once");
            if (action != "decline")
            {
                var preview = await DialogAsync("Review screenshot");
                Assert.Equal(1, calls);
                Assert.Empty(model.Attachments);
                if (action == "attach") await DrawAsync(preview, "screen-preview");
                if (action == "switch")
                {
                    model.SelectChat(host.CreateChat("default", providerId: "codex"));
                    model.Draft = "Another conversation";
                }
                Click(preview, action == "cancel" ? "Cancel" : "Attach to draft");
            }
            await command.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(action == "decline" ? 0 : 1, calls);
            Assert.Equal(action == "switch" ? "Another conversation" : "A private draft", model.Draft);
            if (action == "attach")
            {
                var attachment = Assert.Single(model.Attachments);
                Assert.Equal("image/png", attachment.MediaType);
                var png = Convert.FromBase64String(attachment.DataBase64);
                Assert.True(png.Length <= ScreenCaptureService.MaximumBytes);
                Assert.Equal("PNG"u8.ToArray(), png[1..4]);
                model.RemoveFileCommand.Execute(attachment);
            }
            Assert.Empty(model.Attachments);
            Assert.Null(loop.Last);
            Assert.Empty(host.Store.History(chat.Id));
            Assert.Empty(host.Store.Runs());
        }, loop);
    }

    [AvaloniaFact]
    public async Task ScreenCaptureDoesNotReadPixelsForTheManagedTextOnlyModel()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.SelectChat(host.CreateChat("default", providerId: "qwenpaw-local"));
            var actions = Assert.IsType<WindowActions>(model.Actions);
            actions.CaptureService = new(new ScreenSource(ScreenCaptureScope.VirtualDesktop,
                _ => throw new InvalidOperationException("No screen read is allowed.")), TimeSpan.FromSeconds(10));
            await model.CaptureScreenCommand.ExecuteAsync(null);
            Assert.Empty(window.OwnedWindows);
            Assert.Empty(model.Attachments);
            Assert.Contains("receive an image", model.Notice);
        });
    }
}
