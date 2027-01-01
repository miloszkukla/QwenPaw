using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Coding;
using QwenPaw.Terminal;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task CodingTerminalStartsAtReviewedProjectAndWaitsForOwnerInput()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var selection = new ProjectSelection(host.Workspace("default").Root);
            var project = Directory.CreateDirectory(Path.Combine(host.Root, "ReadingRoom"));
            var next = Directory.CreateDirectory(Path.Combine(host.Root, "Studio"));
            selection.Select(project.FullName);
            window.Model.Navigate("Coding");
            await UntilAsync(() => Named(window, "Terminal") != null);
            selection.Select(next.FullName);
            Press(Named(window, "Terminal")!);
            await UntilAsync(() => window.Model.Error);
            Assert.Empty(window.OwnedWindows);
            Press(Named(window, "Refresh")!);
            await UntilAsync(() => window.GetVisualDescendants().OfType<SelectableTextBlock>()
                .Any(t => t.Text == next.FullName));
            Press(Named(window, "Terminal")!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var terminal = Assert.Single(window.OwnedWindows.OfType<TerminalWindow>());
            try
            {
                Assert.Contains(terminal.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == next.FullName);
                Assert.True(Element<Button>(terminal, "TerminalStart").IsEffectivelyVisible);
                Assert.False(Element<TextBox>(terminal, "TerminalOutput").IsEffectivelyEnabled);
                await DrawAsync(terminal, "project-terminal");
            }
            finally { terminal.Close(); }
            Assert.Null(loop.Last);
            Assert.False(selection.Get().Enabled);
            Assert.Empty(host.Store.Chats("default"));
        }, loop);
    }
}
