using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Desktop.Views;
using QwenPaw.Modes;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task OptionalWorkflowSettingsStageACommandAndShowCurrentProgress()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.Draft = "Check customer totals";
            model.Navigate("Goals and missions");
            Button? Find(string title) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == title && b.IsEffectivelyVisible);
            CheckBox? Enable() => window.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault(b =>
                b.Content?.ToString()?.StartsWith("Enable optional workflows", StringComparison.Ordinal) == true);
            await UntilAsync(() => Enable() != null);
            Assert.Null(Find("Prepare in chat"));
            Enable()!.IsChecked = true;
            await UntilAsync(() => Find("Prepare in chat") != null);
            var view = Assert.Single(window.GetVisualDescendants().OfType<ManagementPage>());
            var mode = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>(), b => b.SelectedItem?.ToString() == "Autopilot");
            mode.SelectedItem = "Ralph";
            Find("Prepare in chat")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(host.ModesEnabled("default"));
            Assert.True(model.InChat);
            Assert.Equal("/ralph Check customer totals", model.Draft);
            Assert.Null(loop.Last);
            var chat = host.CreateChat("default", providerId: "codex");
            model.SelectChat(chat);
            host.Workflows.Start(chat.Id, WorkflowMode.Ralph, "Prepare a report");
            model.Navigate("Goals and missions");
            await UntilAsync(() => Find("Review and continue") != null);
            Find("Review and continue")!.BringIntoView();
            await DrawAsync(window, "workflows");
            Assert.NotNull(Find("View workflow"));
            Assert.NotNull(Find("Cancel workflow"));
            Assert.Null(loop.Last);
        }, loop);
    }
}
