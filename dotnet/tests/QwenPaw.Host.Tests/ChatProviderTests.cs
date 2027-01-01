using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    [Fact]
    public async Task ChatProviderPinSkipsFallbackUntilTheOwnerRestoresAgentDefaults()
    {
        _host.SaveAgent(_host.CurrentAgent with { ProviderId = "ollama", FallbackProviderId = "dashscope" });
        var chat = _host.CreateChat("default");
        chat = _host.Runtime.SetChatProvider(chat, _host.Provider("codex"));
        Assert.Empty(_host.Store.History(chat.Id));
        var pinned = await _host.StartTurn(chat.Id, "One").Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, pinned.State);
        Assert.Null(_loop.Fallback);
        await _host.ChatCommandAsync(chat, "/model reset", Token);
        Assert.Null(_host.Chat(chat.Id).ProviderId);
        var normal = await _host.StartTurn(chat.Id, "Two").Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, normal.State);
        Assert.Equal("dashscope", _loop.Fallback?.Id);
    }

    [Fact]
    public async Task ChatProviderChangeHonorsRunLeasesAndDurablePendingRuns()
    {
        var chat = _host.CreateChat("default");
        var codex = _host.Provider("codex");
        await using var other = new PawHost(_root.FullName, _loop);
        using (other.Runtime.ReserveIdle(chat.Id))
        {
            Assert.Throws<ChatBusyException>(() => _host.Runtime.SetChatProvider(chat, codex));
            await Assert.ThrowsAsync<ChatBusyException>(() => _host.ChatCommandAsync(chat, "/model codex", Token));
        }
        var run = new RunInfo("pending", chat.Id, "offline", "codex", RunState.Running, DateTimeOffset.UtcNow);
        other.Store.SaveRun(run);
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(chat, codex));
        Assert.Throws<InvalidOperationException>(() => _host.Store.SaveChat(chat with { ProviderId = "codex" }));
        Assert.Null(_host.Chat(chat.Id).ProviderId);
        other.Store.SaveRun(run with { State = RunState.Completed, EndedAt = DateTimeOffset.UtcNow });
        Assert.Equal("codex", _host.Runtime.SetChatProvider(chat, codex).ProviderId);
    }

    [Fact]
    public void ChatProviderAndMetadataChangesMergeWithoutResurrectingADeletedConversation()
    {
        var stale = _host.CreateChat("default");
        _host.Store.UpdateChatDetails(stale, "Fresh title", true, true, "work");
        var changed = _host.Runtime.SetChatProvider(stale, _host.Provider("codex"));
        Assert.Equal(("Fresh title", "work", true), (changed.Name, changed.GroupId, changed.Pinned));
        var pinned = _host.Store.UpdateChatDetails(stale, pinned: false);
        Assert.Equal(("codex", "Fresh title", false), (pinned.ProviderId, pinned.Name, pinned.Pinned));
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(stale, _host.Provider("ollama")));
        _host.Store.DeleteChat(stale.Id);
        Assert.Throws<KeyNotFoundException>(() => _host.Runtime.SetChatProvider(stale, _host.Provider("codex")));
        Assert.Throws<KeyNotFoundException>(() => _host.Store.UpdateChatDetails(stale, name: "Old title"));
        Assert.Null(_host.Store.GetChat(stale.Id));
    }

    [Fact]
    public async Task ChatProviderRejectsChangedRegistrationsOwnershipAndDedicatedSessions()
    {
        var chat = _host.CreateChat("default");
        var model = await _host.RegisterGgufAsync("sample", CreateGguf(), token: Token);
        using (WorkspaceLease.Acquire(_host.Root, "gguf:sample", exclusive: true))
            Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(chat, model));
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(chat, model with { BaseUrl = "local://gguf/stale" }));
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(chat with { AgentId = "other" }, model));
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(chat with { StorageId = "old" }, model));
        var bound = _host.Runtime.SetChatProvider(chat, model);
        var revision = _host.Models.Library.Get("sample").Revision;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _host.ForgetGgufAsync("sample", revision, Token));
        _host.Runtime.SetChatProvider(bound, null);
        await _host.ForgetGgufAsync("sample", revision, Token);
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(chat, model));
        _host.Store.SaveChat(chat with { Archived = true });
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(chat, _host.Provider("codex")));
        var mobile = ChatSpec.Create("default", channel: "mobile", source: "mobile");
        _host.Store.SaveChat(mobile);
        Assert.Throws<InvalidOperationException>(() => _host.Runtime.SetChatProvider(mobile, _host.Provider("codex")));
    }
}
