using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ModelCheckRequiresAReviewedRequestAndShowsResultsWithoutSendingAChat()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            window.Model.Navigate("Models");
            Button? Check() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.Content?.ToString() == "Test model" && b.IsEffectivelyVisible && b.IsEnabled &&
                b.GetVisualAncestors().OfType<Border>().Any(card => card.Classes.Contains("card") &&
                    card.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Codex")));
            await UntilAsync(() => Check() != null);
            Check()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var modal = Assert.Single(window.OwnedWindows.OfType<Window>());
            Assert.Null(loop.Last);
            var extras = modal.GetVisualDescendants().OfType<CheckBox>().ToArray();
            Assert.Equal(4, extras.Length);
            Assert.Equal("Video recognition unavailable on this adapter", Assert.Single(extras, c => !c.IsEnabled).Content);
            Assert.All(extras, c => Assert.False(c.IsChecked));
            Button Confirm() => modal.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Run checks");
            var timeout = Assert.Single(modal.GetVisualDescendants().OfType<TextBox>());
            timeout.Text = "0";
            Confirm().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(modal.IsVisible);
            Assert.Null(loop.Last);
            timeout.Text = "120";
            Confirm().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(label => label.Text?.Contains("Text · Supported", StringComparison.Ordinal) == true));
            Assert.Equal(ProviderKind.Codex, loop.Last!.Provider.Kind);
            Assert.Equal("default", loop.Last.AgentId);
            Assert.Empty(loop.Last.Tools);
            Assert.Empty(host.Store.Runs());
            await DrawAsync(window, "model-check");
        }, loop);
    }

    [AvaloniaFact]
    public async Task SilentVideoProbeRequiresExplicitReviewOnASupportedTransport()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            host.SaveProvider(new("swatch", "Synthetic video", ProviderKind.Gemini, "https://example.test", "color"));
            window.Model.Navigate("Models");
            Button? Check() => window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                b.Content?.ToString() == "Test model" && b.IsEffectivelyVisible && b.IsEnabled &&
                b.GetVisualAncestors().OfType<Border>().Any(card => card.Classes.Contains("card") &&
                    card.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == "Synthetic video")));
            await UntilAsync(() => Check() != null);
            Press(Check()!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var modal = Assert.Single(window.OwnedWindows.OfType<Window>());
            var video = modal.GetVisualDescendants().OfType<CheckBox>().Single(c =>
                c.Content?.ToString()?.StartsWith("Video recognition") == true);
            Assert.True(video.IsEnabled);
            Assert.False(video.IsChecked);
            video.IsChecked = true;
            Assert.Null(loop.Last);
            await DrawAsync(modal, "video-probe");
            Press(Named(modal, "Run checks")!);
            await UntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(label => label.Text?.Contains("Video · Unknown", StringComparison.Ordinal) == true));
            var prompt = Assert.Single(loop.Last!.History);
            Assert.Equal("video/mp4", Assert.Single(prompt.Attachments!).MediaType);
            Assert.Empty(loop.Last.Tools);
            Assert.Empty(host.Store.Chats("default", true));
            Assert.Empty(host.Store.Runs());
        }, loop);
    }
}
