using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task TrayMenuAttachesToTheApplicationAndTracksTheShellLanguage()
    {
        await WithWindowAsync((window, _) =>
        {
            var app = Assert.IsType<App>(Application.Current);
            var language = Loc.Language;
            using var tray = new DesktopTray(window);
            try
            {
                tray.Install(app);
                tray.Install(app);
                var icon = Assert.Single(TrayIcon.GetIcons(app)!);
                Assert.Same(window.Icon, icon.Icon);
                Assert.True(icon.IsVisible);
                Assert.IsType<NativeMenuItemSeparator>(icon.Menu!.Items[2]);
                foreach (var choice in Loc.Languages)
                {
                    app.SetLanguage(choice.Code);
                    tray.RefreshLanguage();
                    var labels = icon.Menu.Items.OfType<NativeMenuItem>()
                        .Where(item => item is not NativeMenuItemSeparator).Select(item => item.Header).ToArray();
                    Assert.Equal(new[] { Loc.Get("Tray.Show"), Loc.Get("Tray.Pending"), Loc.Get("Tray.Quit") }, labels);
                }
                tray.Dispose();
                Assert.Empty(TrayIcon.GetIcons(app)!);
            }
            finally { app.SetLanguage(language); }
            return Task.CompletedTask;
        });
    }

    [AvaloniaFact]
    public async Task TrayPromptCancelsOrKeepsTheWindowAvailableAndSettingsResetTheChoice()
    {
        await WithWindowAsync(async (window, host) =>
        {
            using var tray = new DesktopTray(window);
            window.Model.Draft = "Continue the June exhibit";
            Assert.Equal("Ask", DesktopTray.Preference(host));
            Assert.False(tray.RequestClose(WindowCloseReason.OSShutdown, false));
            Assert.False(tray.RequestClose(WindowCloseReason.ApplicationShutdown, false));
            Assert.False(tray.RequestClose(WindowCloseReason.OwnerWindowClosing, false));
            Assert.False(tray.RequestClose(WindowCloseReason.WindowClosing, true));
            Assert.True(tray.RequestClose(WindowCloseReason.WindowClosing, false));
            Assert.True(tray.RequestClose(WindowCloseReason.WindowClosing, false));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var prompt = Assert.Single(window.OwnedWindows.OfType<Window>());
            await DrawAsync(prompt, "tray-close");
            Assert.Equal("Keep QwenPaw running?", prompt.Title);
            Element<CheckBox>(prompt, "RememberClose").IsChecked = true;
            Press(Named(prompt, "Cancel")!);
            await UntilAsync(() => window.OwnedWindows.Count == 0);
            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Assert.Null(host.Store.Setting(DesktopTray.Setting));
            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.True(tray.RequestClose(WindowCloseReason.WindowClosing, false));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            prompt = Assert.Single(window.OwnedWindows.OfType<Window>());
            var remember = Element<CheckBox>(prompt, "RememberClose");
            Assert.False(remember.IsChecked);
            remember.IsChecked = true;
            Press(Element<Button>(prompt, "CloseKeep"));
            await UntilAsync(() => window.WindowState == WindowState.Minimized);
            Assert.True(window.IsVisible);
            Assert.Equal("Keep", DesktopTray.Preference(host));
            tray.Show();
            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.Equal("Continue the June exhibit", window.Model.Draft);
            Assert.True(tray.RequestClose(WindowCloseReason.WindowClosing, false));
            await UntilAsync(() => window.WindowState == WindowState.Minimized);
            Assert.Empty(window.OwnedWindows);
            tray.Show();
            window.Model.Navigate("Settings");
            await DrawAsync(window, "tray-preferences");
            var close = Element<ComboBox>(window, "DesktopCloseAction");
            Assert.Equal("Keep", close.SelectedItem);
            close.SelectedItem = "Ask";
            Assert.Null(host.Store.Setting(DesktopTray.Setting));
            host.Store.SetSetting(DesktopTray.Setting, "unsupported");
            Assert.Equal("Ask", DesktopTray.Preference(host));
        });
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrayQuitAndRememberedQuitCloseWithoutReopeningThePrompt(bool menu)
    {
        await WithWindowAsync(async (window, host) =>
        {
            using var tray = new DesktopTray(window);
            var lifetime = window.Model.Lifetime;
            host.Store.SetSetting(DesktopTray.Setting, menu ? "Keep" : "Quit");
            if (menu)
            {
                window.Hide();
                tray.RequestQuit();
            }
            else Assert.True(tray.RequestClose(WindowCloseReason.WindowClosing, false));
            await UntilAsync(() => !window.IsVisible);
            Assert.True(lifetime.IsCancellationRequested);
            Assert.False(tray.RequestClose(WindowCloseReason.WindowClosing, false));
            tray.Show();
            Assert.False(window.IsVisible);
        });
    }

    [AvaloniaFact]
    public async Task TrayReviewRestoresThePendingChatWithoutDecidingForTheOwner()
    {
        var loop = new MockLoop { Call = new("request", "check_totals", "{}") };
        await WithWindowAsync(async (window, host) =>
        {
            using var tray = new DesktopTray(window);
            tray.Review();
            Assert.Equal("Inbox", window.Model.Page);
            Assert.Equal(Loc.Get("Tray.NonePending"), window.Model.Notice);
            var target = host.CreateChat("default", "June exhibit");
            var binding = new ToolBinding(new("check_totals", "Verify totals", "{}", true),
                (_, _) => throw new InvalidOperationException("Never approve this test action."));
            var run = host.Runtime.Start(target.Id, "Verify the totals", options: new() { ScopedTools = [binding] });
            await UntilAsync(() => run.Snapshot.Approval != null);
            window.Hide();
            tray.Review();
            Assert.True(window.IsVisible);
            Assert.True(window.Model.InChat);
            Assert.Equal(target.Id, window.Model.Chat?.Id);
            Assert.NotNull(window.Model.Approval);
            Assert.Equal(run.Snapshot.Approval, window.Model.Approval);
            Assert.False(run.Completion.IsCompleted);
            tray.RequestQuit();
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var prompt = Assert.Single(window.OwnedWindows.OfType<Window>());
            Press(Named(prompt, "Cancel")!);
            await UntilAsync(() => window.OwnedWindows.Count == 0);
            Assert.True(window.IsVisible);
            Assert.Equal("{}", window.Model.ApprovalArguments);
            window.Model.DecideCommand.Execute("deny");
            await UntilAsync(() => run.Completion.IsCompleted && !window.Model.Busy);
            Assert.True(Assert.Single(host.Store.History(target.Id), m => m.Role == Role.Tool).IsError);
        }, loop);
    }
}
