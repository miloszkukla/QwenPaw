using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Desktop.Views;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task DesktopPetFollowsApprovalsWithoutExposingChatTextOrDeciding()
    {
        var loop = new MockLoop { Call = new("test-id", "write_file", """{"file_path":"private-report.md","content":"private contents"}""") };
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            model.Navigate("Settings");
            await UntilAsync(() => window.GetVisualDescendants().OfType<Button>().Any(b => b.Content?.ToString() == "Show Snowpaw"));
            Assert.Empty(window.OwnedWindows);
            var view = Assert.Single(window.GetVisualDescendants().OfType<ManagementPage>());
            var motion = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(), b => b.Content?.ToString() == "Reduce motion");
            motion.IsChecked = true;
            AnswerButton(view, "Show Snowpaw").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0 || model.Error);
            Assert.False(model.Error, model.Notice);
            var pet = Assert.Single(window.OwnedWindows.OfType<PetWindow>());
            Assert.True(pet.Topmost);
            Assert.False(pet.ShowInTaskbar);
            Assert.False(pet.ShowActivated);
            Assert.Equal("reduced", host.Store.Setting("pet-motion"));
            AnswerButton(pet, "Open chat").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            model.Draft = "Private draft name";
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => model.HasApproval);
            await DrawAsync(pet, "pet-review");
            var strings = pet.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text ?? "").ToArray();
            Assert.Contains("Approval required", strings);
            Assert.DoesNotContain(strings, t => t.Contains("private", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(pet.GetVisualDescendants().OfType<Button>(),
                b => b.Content?.ToString() is "Allow" or "Deny");
            AnswerButton(pet, "Hide").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(window.OwnedWindows);
            Assert.True(model.HasApproval);
            model.DecideCommand.Execute("deny");
            await UntilAsync(() => !model.Busy);
            Assert.False(File.Exists(Path.Combine(host.Workspace("default").Root, "private-report.md")));
        }, loop);
    }

    [AvaloniaFact]
    public async Task DesktopPetCanHideAllLabelsAndReopenInTheSameSession()
    {
        await WithWindowAsync(async (window, host) =>
        {
            window.Model.Navigate("Settings");
            await UntilAsync(() => window.GetVisualDescendants().OfType<Button>().Any(b => b.Content?.ToString() == "Show Snowpaw"));
            var view = Assert.Single(window.GetVisualDescendants().OfType<ManagementPage>());
            var labels = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(), b => b.Content?.ToString() == "Show status labels");
            labels.IsChecked = false;
            for (var i = 0; i < 2; i++)
            {
                AnswerButton(view, "Show Snowpaw").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(() => window.OwnedWindows.Count > 0 || window.Model.Error);
                var pet = Assert.Single(window.OwnedWindows.OfType<PetWindow>());
                await DrawAsync(pet, "pet");
                Assert.True(pet.IsVisible);
                Assert.Equal("off", host.Store.Setting("pet-labels"));
                Assert.DoesNotContain(pet.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.IsEffectivelyVisible && t.Classes.Contains("label"));
                AnswerButton(view, "Hide pet").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Empty(window.OwnedWindows);
            }
        });
    }
}
