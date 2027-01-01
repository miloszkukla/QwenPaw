using Avalonia.Headless.XUnit;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ChatProviderPickerProtectsAnIdleDraftAndDoesNotRevertANewerTitle()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default");
            var model = window.Model;
            model.SelectChat(chat);
            model.Draft = "A draft for later";
            var provider = host.Provider("codex");
            using (host.Runtime.ReserveIdle(chat.Id))
                model.ChooseProviderCommand.Execute(provider);
            Assert.True(model.Error);
            Assert.Null(host.Chat(chat.Id).ProviderId);
            host.Store.UpdateChatDetails(chat, "Edited elsewhere", true);
            model.ChooseProviderCommand.Execute(provider);
            Assert.Equal(provider.Id, model.Provider.Id);
            Assert.Equal("Edited elsewhere", model.Chat!.Name);
            Assert.True(model.Chat.Pinned);
            Assert.Equal("A draft for later", model.Draft);
            Assert.Empty(host.Store.History(chat.Id));
        });
    }
}
