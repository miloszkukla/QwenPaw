using Avalonia;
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
    public async Task ChatProviderFlyoutResetsOnlyTheCurrentChatAndKeepsItsDraftAcrossLanguages()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                var model = window.Model;
                var picker = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ModelPicker");
                var flyout = Assert.IsType<Flyout>(picker.Flyout);
                var panel = Assert.IsType<StackPanel>(flyout.Content);
                var heading = panel.Children.OfType<TextBlock>().Single();
                var reset = panel.Children.OfType<Button>().Single(b => AutomationProperties.GetAutomationId(b) == "UseAgentDefault");
                var choose = model.ChooseProviderCommand;
                var restore = model.UseAgentDefaultCommand;
                var send = Element<Button>(window, "Send").Command;
                var agent = host.CurrentAgent;
                var provider = host.Provider(agent.ProviderId == "codex" ? "qwenpaw-local" : "codex");
                var chat = host.CreateChat(agent.Id, "Use agent default");
                var other = host.CreateChat(agent.Id, "Another chat", provider.Id);
                const string draft = "/model {0} · 使用智能体默认模型";
                const string message = "Model for this chat";
                host.Store.Append(chat.Id, new(Role.User, message));

                async Task OpenAsync()
                {
                    flyout.ShowAt(picker);
                    await UntilAsync(() => flyout.IsOpen && panel.IsEffectivelyVisible && heading.Bounds.Width > 0);
                }

                await OpenAsync();
                Assert.Equal(Loc.Get("Chat.AgentDefaultModel"), heading.Text);
                Assert.False(reset.IsVisible);
                flyout.Hide();
                model.SelectChat(chat);
                model.Draft = draft;
                var attachment = new Attachment("fixture.txt", "text/plain", "dGVzdA==");
                model.Attachments.Add(attachment);
                foreach (var language in Loc.Languages)
                {
                    await OpenAsync();
                    Assert.False(reset.IsVisible);
                    var row = panel.GetVisualDescendants().OfType<Button>()
                        .Single(b => b.DataContext is ProviderProfile profile && profile.Id == provider.Id);
                    row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(flyout.IsOpen);
                    Assert.Equal(provider.Id, host.Chat(chat.Id).ProviderId);
                    Assert.Equal(provider.Id, model.Provider.Id);
                    Assert.Equal(draft, model.Draft);

                    await OpenAsync();
                    app.SetLanguage(language.Code);
                    model.Refresh();
                    await UntilAsync(() => heading.Text == Loc.Get("Chat.ModelForChat") &&
                        AutomationProperties.GetName(reset) == Loc.Get("Chat.UseAgentDefault"));
                    Assert.True(reset.IsEffectivelyVisible);
                    Assert.Equal(Loc.Get("Chat.UseAgentDefault"), Assert.IsType<TextBlock>(reset.Content).Text);
                    Assert.Equal(Loc.Get("Chat.ChooseModel"), AutomationProperties.GetName(picker));
                    Assert.Equal(provider.Id, model.Chat!.ProviderId);
                    Assert.Equal(draft, Element<TextBox>(window, "ComposerInput").Text);
                    reset.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(flyout.IsOpen);
                    Assert.False(model.HasProviderOverride);
                    Assert.Null(host.Chat(chat.Id).ProviderId);
                    Assert.Equal(agent.ProviderId, model.Provider.Id);
                    Assert.Equal(agent.ProviderId, host.CurrentAgent.ProviderId);
                    Assert.Equal(provider.Id, host.Chat(other.Id).ProviderId);
                    Assert.Equal(chat.Id, model.Chat.Id);
                    Assert.Equal(chat.Name, model.Header);
                    Assert.Equal(message, Assert.Single(host.Store.History(chat.Id)).Text);
                    Assert.Equal(draft, model.Draft);
                    Assert.Same(attachment, Assert.Single(model.Attachments));
                    Assert.Same(send, Element<Button>(window, "Send").Command);
                    Assert.Same(choose, model.ChooseProviderCommand);
                    Assert.Same(restore, model.UseAgentDefaultCommand);
                }
            });
        }
        finally { app.SetLanguage(original); }
    }

    [AvaloniaFact]
    public async Task ChatProviderResetHonorsBusyAndStaleChatsEvenWhenPinnedToTheDefault()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var agent = host.CurrentAgent;
            var chat = host.CreateChat(agent.Id, "Original", agent.ProviderId);
            model.SelectChat(chat);
            model.Draft = "Keep this draft";
            Assert.True(model.HasProviderOverride);
            using (host.Runtime.ReserveIdle(chat.Id))
                model.UseAgentDefaultCommand.Execute(null);
            Assert.True(model.Error);
            Assert.Equal(agent.ProviderId, host.Chat(chat.Id).ProviderId);
            model.DismissCommand.Execute(null);
            var other = host.Provider(agent.ProviderId == "codex" ? "qwenpaw-local" : "codex");
            var newer = host.Runtime.SetChatProvider(chat, other);
            host.Store.UpdateChatDetails(newer, "Updated elsewhere", true);
            model.UseAgentDefaultCommand.Execute(null);
            Assert.True(model.Error);
            Assert.Equal(other.Id, host.Chat(chat.Id).ProviderId);
            model.Refresh();
            model.UseAgentDefaultCommand.Execute(null);
            Assert.Null(host.Chat(chat.Id).ProviderId);
            Assert.Equal(agent.ProviderId, model.Provider.Id);
            Assert.Equal("Updated elsewhere", model.Header);
            Assert.True(model.Chat!.Pinned);
            Assert.Equal("Keep this draft", model.Draft);
            Assert.Empty(host.Store.History(chat.Id));
        });
    }
}
