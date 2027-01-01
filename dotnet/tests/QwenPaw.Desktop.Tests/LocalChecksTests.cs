using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task LocalChecksInspectTheOpenProfileWithoutReadingContentIntoTheReportOrRunningAModel()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "private-fixture-title");
            host.Store.Append(chat.Id, new ChatMessage(Role.User, "private-fixture-message"));
            window.Model.SelectChat(chat);
            window.Model.Navigate("Settings");
            Button? Check() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.Content?.ToString() == "Run local checks" && b.IsEffectivelyVisible && b.IsEnabled);
            await UntilAsync(() => Check() != null);
            Check()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var modal = Assert.Single(window.OwnedWindows.OfType<Window>());
            Assert.Equal("Local checks", modal.Title);
            await DrawAsync(modal, "diagnostics");
            var output = string.Join("\n", modal.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
            Assert.Contains("passed", output);
            Assert.DoesNotContain("· 1 warnings", output);
            Assert.DoesNotContain("· 1 errors", output);
            Assert.DoesNotContain("private-fixture", output);
            Assert.DoesNotContain(host.Root, output);
            Assert.Null(loop.Last);
            Assert.Empty(host.Store.Runs());
            modal.Close();
        }, loop);
    }
}
