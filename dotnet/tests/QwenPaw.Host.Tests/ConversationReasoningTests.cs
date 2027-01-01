using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Fact]
    public async Task SlashReasoningOverridesOneChatAndOnlyChangesTheNextSelectedModelRequest()
    {
        var chat = _host.CreateChat("default", "Reasoning", "codex");
        var other = _host.CreateChat("default", "Unchanged", "codex");
        var selected = _host.Provider("codex");
        var inherited = await _host.ChatCommandAsync(chat, "/model reasoning", Token);
        Assert.Contains("reasoning max (inherited)", inherited);
        Assert.Contains("medium", inherited);
        var changed = await _host.ChatCommandAsync(chat, "/model reasoning medium", Token);
        Assert.Contains("reasoning medium", changed);
        Assert.DoesNotContain("inherited", changed);
        Assert.Empty(_host.Store.Runs());
        Assert.Empty(_host.Store.History(chat.Id));

        async Task<string?> SentEffort(string id)
        {
            var run = _host.StartTurn(id, "Inspect a synthetic request");
            Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
            return _loop.Primary!.ReasoningEffort;
        }
        Assert.Equal("medium", await SentEffort(chat.Id));
        Assert.Equal("max", await SentEffort(other.Id));
        Assert.Equal(selected, _host.Provider("codex"));
        await _host.ChatCommandAsync(_host.Chat(chat.Id), "/model ollama", Token);
        Assert.Null(await SentEffort(chat.Id));
        await _host.ChatCommandAsync(_host.Chat(chat.Id), "/model codex", Token);
        Assert.Equal("medium", await SentEffort(chat.Id));
        await _host.ChatCommandAsync(_host.Chat(chat.Id), "/model reasoning reset", Token);
        Assert.Equal("max", await SentEffort(chat.Id));
        Assert.Null(_host.Chat(chat.Id).ReasoningPreferences);
    }

    [Fact]
    public async Task FallbackUsesOnlyItsOwnMatchingPreference()
    {
        var primary = new ProviderProfile("offline-a", "Primary", ProviderKind.OpenAI, "https://a.invalid/v1", "same");
        var secondary = primary with { Id = "offline-b", Name = "Secondary", BaseUrl = "https://b.invalid/v1" };
        _host.Store.SaveProvider(primary);
        _host.Store.SaveProvider(secondary);
        _host.SaveAgent(_host.CurrentAgent with { ProviderId = primary.Id, FallbackProviderId = secondary.Id });
        var chat = _host.CreateChat("default", "Reasoning", secondary.Id);
        chat = _host.Runtime.SetChatReasoning(chat, secondary, "low");
        chat = _host.Runtime.SetChatProvider(chat, null);
        chat = _host.Runtime.SetChatReasoning(chat, primary, "high");
        var run = _host.StartTurn(chat.Id, "Read preference");
        Assert.Equal(RunState.Completed, (await run.Completion.WaitAsync(Token)).State);
        Assert.Equal("high", _loop.Primary!.ReasoningEffort);
        Assert.Equal("low", _loop.Fallback!.ReasoningEffort);
        Assert.Null(_host.Provider(secondary.Id).ReasoningEffort);
        Assert.Null(_host.Provider(primary.Id).ReasoningEffort);
    }
}
