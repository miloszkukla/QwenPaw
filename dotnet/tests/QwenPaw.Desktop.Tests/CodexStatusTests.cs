using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using QwenPaw.Harness;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task CodexStatusRunsOnlyOnRequestAndNeverChangesTheModelOrDraft()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var shell = window.Model;
            shell.Draft = "Private draft";
            var saved = shell.Provider;
            int calls = 0;
            var state = CodexLoginStatus.Inconclusive;
            shell.CheckCodexLogin = _ =>
            {
                calls++;
                return Task.FromResult(state);
            };
            shell.Navigate("Models");
            await UntilAsync(() => Named(window, Loc.Get("Codex.Check")) != null);
            var button = Element<Button>(window, "CheckCodex-codex");
            var login = Element<TextBlock>(window, "CodexStatus-codex");
            Assert.False(login.IsVisible);
            Assert.Equal(0, calls);
            foreach (var (value, key) in new[]
            {
                (CodexLoginStatus.Inconclusive, "Codex.Inconclusive"), (CodexLoginStatus.MissingCli, "Codex.Missing"),
                (CodexLoginStatus.SignedOut, "Codex.SignedOut"), (CodexLoginStatus.ApiKey, "Codex.ApiKey"),
                (CodexLoginStatus.ChatGpt, "Codex.ChatGpt")
            })
            {
                state = value;
                Press(button);
                Assert.True(login.IsVisible);
                Assert.Equal(Loc.Get(key), login.Text);
            }
            Assert.Equal(5, calls);
            Assert.Equal(saved, shell.Provider);
            Assert.Equal("Private draft", shell.Draft);
            Assert.Empty(host.Store.Runs());
            Assert.Empty(host.Store.Chats("default", includeArchived: true));
            await DrawAsync(window, "codex-login");
        });
    }

    [AvaloniaFact]
    public async Task LeavingModelsCancelsTheCodexStatusCheck()
    {
        await WithWindowAsync(async (window, _) =>
        {
            var cancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var shell = window.Model;
            shell.CheckCodexLogin = async token =>
            {
                using var registered = token.Register(() => cancellation.TrySetResult());
                await Task.Delay(Timeout.Infinite, token);
                return CodexLoginStatus.MissingCli;
            };
            shell.Navigate("Models");
            await UntilAsync(() => Named(window, Loc.Get("Codex.Check")) != null);
            var button = Element<Button>(window, "CheckCodex-codex");
            Press(button);
            Assert.False(button.IsEnabled);
            shell.Navigate("Chat");
            await UntilAsync(() => cancellation.Task.IsCompleted && button.IsEnabled);
            Assert.False(shell.Error);
        });
    }
}
