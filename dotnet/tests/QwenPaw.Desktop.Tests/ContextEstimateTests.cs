using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ContextTracksTheLastAnswerAndTheSelectedModelAfterReopening()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var profile = host.Provider("codex");
            var chat = host.CreateChat("default", "Counting retained messages", profile.Id);
            var prompt = new ChatMessage(Role.User, "What should I pack for Bergen?");
            var answer = new ChatMessage(Role.Assistant, "A waterproof jacket, layers and good walking shoes.");
            host.Store.Append(chat.Id, prompt);
            var last = await new ScrollContextManager(host.Store, chat).PrepareAsync(profile, "Assistant instructions", []);
            host.Store.Append(chat.Id, answer);
            var state = host.Store.Setting("scroll:" + chat.Id);
            var shell = window.Model;
            shell.SelectChat(chat);
            shell.ToggleContextCommand.Execute(null);
            var panel = shell.Context;
            await UntilAsync(() => panel.HasEstimate);
            var tokens = QwenTokenCounter.Instance.Count(prompt) + QwenTokenCounter.Instance.Count(answer);
            Assert.Equal(tokens, panel.Estimate!.Tokens);
            Assert.Equal(last.Tokens, panel.Estimate.LastInputTokens);
            Assert.Equal(profile.ContextSize, panel.Budget);
            Assert.Equal(panel.Usage, Element<TextBlock>(window, "RetainedUsage").Text);
            var expander = Element<Expander>(window, "TokenDetails");
            expander.IsExpanded = true;
            window.UpdateLayout();
            Assert.Equal(panel.Breakdown, Element<TextBlock>(window, "TokenBreakdown").Text);
            Assert.DoesNotContain("Bergen", panel.Breakdown);
            var local = host.Provider("qwenpaw-local");
            shell.ChooseProviderCommand.Execute(local);
            await UntilAsync(() => panel.HasEstimate);
            Assert.Equal(tokens, panel.Estimate!.Tokens);
            Assert.Equal(local.ContextSize, panel.Budget);
            Assert.Null(panel.Estimate.LastInputTokens);
            Assert.False(panel.HasLastInput);
            Assert.Equal(100d * tokens / local.ContextSize, panel.Percent);
            Assert.Equal(state, host.Store.Setting("scroll:" + chat.Id));
            await DrawAsync(window, "context-estimate");
        });
    }

    [AvaloniaFact]
    public async Task ContextDiscardsPendingEstimatesAfterChangingChatsAndNeverCountsTheDraft()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var first = host.CreateChat("default", "First");
            var second = host.CreateChat("default", "Second");
            host.Store.Append(first.Id, new(Role.User, new string('A', 3600)));
            var shell = window.Model;
            shell.SelectChat(first);
            shell.SelectChat(second);
            shell.Draft = "draft excluded";
            await UntilAsync(() => shell.Context.HasEstimate);
            Assert.Equal(0, shell.Context.Estimate!.Tokens);
            Assert.Equal(0, shell.Context.Percent);
            Assert.Equal("draft excluded", shell.Draft);
            Assert.Null(host.Store.Setting("scroll:" + first.Id));
            Assert.Null(host.Store.Setting("scroll:" + second.Id));
        });
    }
}
