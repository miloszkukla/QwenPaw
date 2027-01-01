using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ReasoningChoiceFollowsTheConversationAndModelWithoutSendingTheDraft()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var codex = host.Provider("codex");
            var chat = host.CreateChat("default", "Itinerary", "codex");
            var other = host.CreateChat("default", "Overview", "codex");
            model.SelectChat(chat);
            model.Draft = "Review the train times";
            var picker = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ModelPicker");
            var flyout = Assert.IsType<Flyout>(picker.Flyout);
            var menu = Assert.IsType<StackPanel>(flyout.Content);
            var button = menu.Children.OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "ChooseReasoning");

            async Task ChooseAsync(string? value)
            {
                flyout.ShowAt(picker);
                await UntilAsync(() => flyout.IsOpen && button.IsEffectivelyVisible && button.Bounds.Width > 0);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(() => !flyout.IsOpen && window.OwnedWindows.Count > 0);
                var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
                var choice = Element<ComboBox>(dialog, "EffortOptions");
                if (value == null)
                {
                    Assert.Equal("medium", choice.SelectedItem);
                    choice.SelectedIndex = 0;
                }
                else
                {
                    Assert.Contains("(max)", choice.SelectedItem?.ToString());
                    choice.SelectedItem = value;
                    await DrawAsync(dialog, "reasoning-choice");
                }
                dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Save")
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(() => !model.ChooseReasoningCommand.IsRunning);
                Assert.False(model.Error, model.Notice);
            }

            await ChooseAsync("medium");
            Assert.Contains("medium", model.ReasoningLabel);
            Assert.Equal("medium", ChatReasoning.Preference(host.Chat(chat.Id), codex));
            model.SelectChat(other);
            Assert.Contains("Model default", model.ReasoningLabel);
            model.SelectChat(host.Chat(chat.Id));
            model.ChooseProviderCommand.Execute(host.Provider("qwenpaw-local"));
            Assert.False(model.HasReasoningChoice);
            model.ChooseProviderCommand.Execute(codex);
            Assert.True(model.HasReasoningChoice);
            Assert.Contains("medium", model.ReasoningLabel);
            await ChooseAsync(null);
            Assert.Null(host.Chat(chat.Id).ReasoningPreferences);
            Assert.Equal("Review the train times", model.Draft);
            Assert.Equal("max", host.Provider("codex").ReasoningEffort);
            Assert.Empty(host.Store.History(chat.Id));
            Assert.Empty(host.Store.Runs());
        });
    }

    [AvaloniaFact]
    public async Task ANewChatCanSetReasoningBeforeItsFirstMessageAndDismissWithoutCreatingAChat()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var codex = host.Provider("codex");
            model.ChooseProviderCommand.Execute(codex);
            model.Draft = "New topic";
            foreach (var save in new[] { false, true })
            {
                var command = model.ChooseReasoningCommand.ExecuteAsync(null);
                await UntilAsync(() => window.OwnedWindows.Count > 0);
                var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
                Element<ComboBox>(dialog, "EffortOptions").SelectedItem = "low";
                dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == (save ? "Save" : "Cancel"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await command.WaitAsync(TestContext.Current.CancellationToken);
                if (!save)
                {
                    Assert.Null(model.Chat);
                    Assert.Empty(host.Store.Chats("default"));
                }
            }
            Assert.False(model.Error, model.Notice);
            var chat = Assert.Single(host.Store.Chats("default"));
            Assert.Equal("low", ChatReasoning.Preference(chat, codex));
            Assert.Equal("New topic", model.Draft);
            Assert.Equal(chat.Id, model.Chat!.Id);
            Assert.Null(model.Chat.ProviderId);
            Assert.Empty(host.Store.History(chat.Id));
        });
    }
}
