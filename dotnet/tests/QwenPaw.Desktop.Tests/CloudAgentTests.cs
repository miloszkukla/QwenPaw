using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.CloudAgents;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task CloudAgentControlsRequireAnExplicitSelectionBeforeOfferingAnyDestinations()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Review the inventory");
            host.SaveCloudAgents(chat.AgentId, "",
            [
                new CloudAgent("inventory", "https://inventory.example.org/fixture"),
                new CloudAgent("archive", "https://archive.example.org", CloudAuth.Bearer, "PAW_CLOUD_TOKEN")
            ]);
            window.Model.SelectChat(chat);
            window.Model.Navigate("Connections");
            async Task ClickAsync(Window owner, string title)
            {
                Button? Find() => owner.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
                    b.Content?.ToString() == title && b.IsEffectivelyVisible && b.IsEnabled);
                await UntilAsync(() => Find() != null);
                Find()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            await ClickAsync(window, "Cloud agents");
            await ClickAsync(window, "Connect cloud agents");
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var modal = Assert.Single(window.OwnedWindows.OfType<Window>());
            await ClickAsync(modal, "Connect");
            Assert.True(modal.IsVisible);
            Assert.Empty(host.ConnectedCloud(chat.Id));
            var selected = Assert.Single(modal.GetVisualDescendants().OfType<CheckBox>(), b => b.Content?.ToString() == "inventory");
            selected.IsChecked = true;
            await DrawAsync(modal, "cloud-trust");
            await ClickAsync(modal, "Connect");
            await UntilAsync(() => host.ConnectedCloud(chat.Id).Count > 0);
            Assert.Equal("inventory", Assert.Single(host.ConnectedCloud(chat.Id)).Alias);
            await ClickAsync(window, "Disconnect cloud agents");
            await UntilAsync(() => host.ConnectedCloud(chat.Id).Count == 0);
            Assert.Null(loop.Last);
        }, loop);
    }
}
