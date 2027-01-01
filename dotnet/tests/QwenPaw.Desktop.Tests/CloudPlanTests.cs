using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.CloudPlans;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task CloudPlanDecisionsRequireAnExplicitOwnerActionForTheShownRevision()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var chat = host.CreateChat("default", "Options for inventory", providerId: "codex");
            model.SelectChat(chat);
            var plans = host.CloudPlans;
            var comparison = plans.Compare(chat.Id, 0, """
                [[["VM","Web","2 CPUs","West","1","Monthly","1 mo","$36","$6","$30"],
                  ["Total","","","","","","","","","$30 per month"]],
                 [["VM","Web","4 CPUs","West","1","Monthly","1 mo","$65","$10","$55"],
                  ["Total","","","","","","","","","$55 per month"]]]
                """, """["Development","High availability"]""", TestContext.Current.CancellationToken);
            model.Navigate("Apps");
            static Button? Find(Window owner, string title) => owner.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == title && b.IsEffectivelyVisible && b.IsEnabled);
            async Task ClickAsync(Window owner, string title)
            {
                await UntilAsync(() => Find(owner, title) != null);
                Find(owner, title)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            await ClickAsync(window, "Cloud plans");
            await UntilAsync(() => Find(window, "Choose 1") != null);
            var toggle = Assert.Single(window.GetVisualDescendants().OfType<CheckBox>(),
                c => c.Content?.ToString() == "Allow the agent to propose edits in this chat");
            toggle.IsChecked = true;
            Assert.True(host.CloudPlanToolsEnabled(chat.Id));
            await DrawAsync(window, "cloud-plans");
            await ClickAsync(window, "Choose 1");
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var first = Assert.Single(window.OwnedWindows.OfType<Window>());
            await ClickAsync(first, "Cancel");
            Assert.Null(plans.Load(chat.Id).Comparison!.Choice);
            await ClickAsync(window, "Choose 2");
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var stale = Assert.Single(window.OwnedWindows.OfType<Window>());
            plans.RequestChanges(chat.Id, comparison.Revision, comparison.Comparison!.Id, "Please include support.",
                TestContext.Current.CancellationToken);
            await ClickAsync(stale, "Record decision");
            Assert.True(stale.IsVisible);
            Assert.Equal(ProposalStatus.ChangesRequested, plans.Load(chat.Id).Comparison!.Status);
            await ClickAsync(stale, "Cancel");
            await ClickAsync(window, "Refresh");
            await UntilAsync(() => Find(window, "Choose 1") == null);
            var feedback = plans.Load(chat.Id).Comparison!.Choice!;
            Assert.Null(feedback.ProposalNumber);
            Assert.Equal("Please include support.", feedback.Notes);
            plans.Compare(chat.Id, 2, """[["VM","Web","2 CPUs","West","1","Monthly","1 mo","$36","$6","$30"]]""",
                cancellationToken: TestContext.Current.CancellationToken);
            await ClickAsync(window, "Refresh");
            await ClickAsync(window, "Choose 1");
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            await ClickAsync(Assert.Single(window.OwnedWindows.OfType<Window>()), "Record decision");
            await UntilAsync(() => Find(window, "Choose 1") == null);
            Assert.Equal(1, plans.Load(chat.Id).Comparison!.Choice?.ProposalNumber);
            Assert.Null(loop.Last);
        }, loop);
    }
}
