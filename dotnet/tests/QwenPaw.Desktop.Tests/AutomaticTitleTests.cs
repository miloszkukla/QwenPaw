using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task AutomaticTitleRefreshesJustTheConversationAndNeverReplacesTheLatestDraft()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.Navigate("Models");
            await UntilAsync(() => Named(window, "Context") != null);
            Press(Named(window, "Context")!);
            await UntilAsync(() => Named(window, "Save title settings") != null);
            Assert.False(Element<CheckBox>(window, "AutomaticTitles").IsChecked);
            Element<CheckBox>(window, "AutomaticTitles").IsChecked = true;
            Element<TextBox>(window, "TitleTimeout").Text = "41.75";
            Press(Named(window, "Save title settings")!);
            await UntilAsync(() => host.ChatTitles("default") == new ChatTitleOptions(true, 41.75) &&
                Named(window, "Save title settings") != null);
            await DrawAsync(window, "automatic-titles");
            var chat = host.CreateChat("default", providerId: "codex");
            model.SelectChat(chat);
            model.Draft = "A work in progress";
            var run = host.StartTurn(chat.Id, "Plan the release");
            var info = await run.Completion.WaitAsync(TestContext.Current.CancellationToken);
            await host.WaitForChatTitleAsync(info.Id, TestContext.Current.CancellationToken);
            await UntilAsync(() => model.Header.Contains("Ready for review") &&
                model.Recent.Any(row => row.Spec.Id == chat.Id && row.Name == model.Header));
            Assert.Equal("A work in progress", model.Draft);
            Assert.False(model.Busy);
            Assert.Equal(2, host.Store.History(chat.Id).Count);
            Assert.Equal(host.Chat(chat.Id).Name, model.Chat!.Name);
        });
    }
}
