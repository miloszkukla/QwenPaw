using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Channels;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private sealed class UncertainChannel : ITextChannel
    {
        public string Name => "telegram";
        public int Attempts { get; private set; }

        public Task RunAsync(IChannelHandler handler, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No listener is needed.");

        public Task<IReadOnlyList<string>> SendAsync(ChannelTarget target, string text, CancellationToken cancellationToken)
        {
            Attempts++;
            throw new IOException("Synthetic diagnostic 1138");
        }

        public void Dispose() { }
    }

    [AvaloniaFact]
    public async Task ReviewingAnUncertainChannelDeliveryCannotResendIt()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var token = TestContext.Current.CancellationToken;
            using var channel = new UncertainChannel();
            var bridge = new ChannelBridge(host, "default", channel);
            var incoming = new IncomingMessage("telegram", "event", "sender", "session", new("room"),
                "Private message for the receiving model", false);
            await Assert.ThrowsAsync<IOException>(() => bridge.HandleAsync(incoming, token));
            var receipt = Assert.Single(host.DeliveryReceipts("default"));
            Assert.True(receipt.NeedsReview);
            window.Model.Navigate("Connections");
            await UntilAsync(() => Named(window, "Channels") != null);
            Press(Named(window, "Channels")!);
            await UntilAsync(() => Named(window, "Delivery receipts") != null);
            Press(Named(window, "Delivery receipts")!);
            await UntilAsync(() => Named(window, "Record verification") != null);
            await DrawAsync(window, "delivery-receipts");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                b => b.Text?.Contains("Synthetic diagnostic", StringComparison.Ordinal) == true);
            Press(Named(window, "Record verification")!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            const string note = "Verified once in the team channel.";
            Element<TextBox>(dialog, "DeliveryNote").Text = note;
            Press(Named(dialog, "Mark reviewed")!);
            await UntilAsync(() => host.GetDeliveryReceipt("default", receipt.Id)?.ResolutionNote == note);
            await UntilAsync(() => Named(window, "Record verification") == null);
            await bridge.HandleAsync(incoming, token);
            Assert.Equal(1, channel.Attempts);
            Assert.False(Assert.Single(host.DeliveryReceipts("default")).NeedsReview);
        });
    }
}
