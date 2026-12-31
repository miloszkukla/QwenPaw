using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static async Task StartPairingAsync(MainWindow window, string origin = "https://docs.example.org")
    {
        window.Model.Navigate("Connections");
        Button? Find(string text) => window.GetVisualDescendants().OfType<ManagementPage>()
            .SelectMany(page => page.GetVisualDescendants().OfType<Button>())
            .FirstOrDefault(b => b.Content?.ToString() == text);
        await UntilAsync(() => Find("Chrome") != null);
        Find("Chrome")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => Find("Start pairing") != null);
        var page = Assert.Single(window.GetVisualDescendants().OfType<ManagementPage>());
        page.GetVisualDescendants().OfType<TextBox>().Single(b => b.PlaceholderText == "https://docs.example.org").Text = origin;
        Find("Start pairing")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await UntilAsync(() => window.Model.Error || window.Model.SharingChrome);
    }

    [AvaloniaFact]
    public async Task ChromeSharingIsLocalAndEndsWithOneTurn()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            model.Draft = "Check reading progress";
            await StartPairingAsync(window);
            Assert.False(model.Error, model.Notice);
            Assert.True(model.SharingChrome && model.PairingChrome && model.InChat);
            Assert.Equal("Check reading progress", model.Draft);
            var code = Assert.IsType<string>(model.ChromeCode);
            Assert.Equal(43, code.Length);
            Assert.DoesNotContain(code, model.ChromeStatusText ?? "");
            Assert.DoesNotContain(code, model.Notice ?? "");
            model.Draft = code;
            await model.SendCommand.ExecuteAsync(null);
            Assert.True(model.Error);
            Assert.Null(loop.Last);
            Assert.Empty(host.Store.History(model.Chat!.Id));
            model.Draft = "Check reading progress";
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            Assert.False(model.Error, model.Notice);
            Assert.Contains(loop.Last!.Tools, t => t.Name == "chrome_tab");
            Assert.DoesNotContain(loop.Last.History, m => m.Text.Contains(code, StringComparison.Ordinal));
            Assert.DoesNotContain(host.Store.History(model.Chat.Id), m => m.Text.Contains(code, StringComparison.Ordinal));
            Assert.Null(model.ChromeCode);
            Assert.False(model.SharingChrome);
            model.Draft = "How about tomorrow?";
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            Assert.DoesNotContain(loop.Last.Tools, t => t.Name == "chrome_tab");
        }, loop);
    }

    [AvaloniaTheory]
    [InlineData("new")]
    [InlineData("tools")]
    [InlineData("page")]
    [InlineData("stop")]
    public async Task ChromeShareIsRevokedWhenOwnerLeavesItsScope(string action)
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.SelectChat(host.CreateChat("default", providerId: "codex"));
            await StartPairingAsync(window);
            Assert.False(model.Error, model.Notice);
            Assert.True(model.SharingChrome);
            switch (action)
            {
                case "new": model.NewChat(); break;
                case "tools": model.ToggleToolsCommand.Execute(null); break;
                case "page": model.Navigate("Settings"); break;
                case "stop": model.StopChromeCommand.Execute(null); break;
            }
            Assert.False(model.SharingChrome || model.PairingChrome);
            Assert.Null(model.ChromeStatusText);
            Assert.Null(model.ChromeCode);
            Assert.Empty(model.Messages);
        });
    }

    [AvaloniaFact]
    public async Task ChromeRejectsNonLocalSessionsAndInvalidOriginsBeforePairing()
    {
        await WithWindowAsync(async (window, host) =>
        {
            await StartPairingAsync(window, "https://docs.example.org/page");
            Assert.True(window.Model.Error);
            Assert.False(window.Model.SharingChrome);
            Assert.Null(window.Model.Chat);
            var chat = ChatSpec.Create("default", "Mobile", channel: "mobile", source: "mobile");
            host.Store.SaveChat(chat);
            window.Model.SelectChat(chat);
            await StartPairingAsync(window);
            Assert.True(window.Model.Error);
            Assert.False(window.Model.SharingChrome);
            Assert.Null(window.Model.ChromeCode);
        });
    }
}
