using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class ChatReasoningTests
{
    [Theory]
    [InlineData(ProviderKind.Codex, "codex://local", "gpt-6.3-astra", "low medium high xhigh max")]
    [InlineData(ProviderKind.OpenAI, "https://offline.invalid/v1", "gpt-6.3-astra", "low medium high xhigh")]
    [InlineData(ProviderKind.Responses, "https://offline.invalid/v1", "gpt-6.3-astra", "low medium high xhigh max")]
    [InlineData(ProviderKind.Responses, "https://offline.invalid/v1", "gpt-5.6", "none low medium high xhigh max")]
    [InlineData(ProviderKind.OpenAI, "https://offline.invalid/v1", "gpt-5", "minimal low medium high")]
    [InlineData(ProviderKind.OpenAI, "https://offline.invalid/v1", "deepseek-v4-pro", "low high max")]
    [InlineData(ProviderKind.OpenAI, "https://offline.invalid/v1", "custom", "low medium high")]
    [InlineData(ProviderKind.Ollama, "http://localhost:11434/v1/", "custom", "low medium high")]
    [InlineData(ProviderKind.OpenAI, "https://dashscope.aliyuncs.com/compatible-mode/v1", "qwen4-max", "off low high xhigh")]
    [InlineData(ProviderKind.OpenAI, "https://dashscope-intl.aliyuncs.com/v1", "qwen3.8-max", "off")]
    [InlineData(ProviderKind.OpenAI, "https://dashscope.aliyuncs.com/v1", "deepseek-v4-flash", "off high max")]
    [InlineData(ProviderKind.OpenAI, "https://dashscope.aliyuncs.com/v1", "glm-5.3", "low high max")]
    [InlineData(ProviderKind.OpenAI, "https://dashscope.aliyuncs.com/v1", "kimi-k3.1-pro", "off low medium high max")]
    [InlineData(ProviderKind.OpenAI, "https://dashscope.aliyuncs.com/v1", "kimi/kimi-k3.1-pro", "max")]
    public void ChoicesMatchTheActiveWireAndEachRoundTrips(ProviderKind kind, string url, string id, string options)
    {
        var profile = Primary with { Kind = kind, Model = id, BaseUrl = url };
        _store.SaveProvider(profile);
        var offered = ChatReasoning.Options(profile);
        Assert.Equal(options.Split(' '), offered);
        if (offered is IList<string> list)
            Assert.Throws<NotSupportedException>(() => list[0] = "changed");
        var chat = _chat;
        foreach (var effort in offered)
        {
            chat = _store.SetChatReasoning(chat, profile, effort);
            Assert.Equal(effort, ChatReasoning.Preference(Current, profile));
            Assert.Equal(profile with { ReasoningEffort = effort }, ChatReasoning.Resolve(Current, profile));
            Assert.Single(chat.ReasoningPreferences!);
        }
        Assert.Equal(_chat, _store.SetChatReasoning(chat, profile, null));
        Assert.Same(profile, ChatReasoning.Resolve(Current, profile));
    }

    [Theory]
    [InlineData(ProviderKind.Anthropic, "https://offline.invalid", "claude-sonnet-4-6")]
    [InlineData(ProviderKind.Gemini, "https://offline.invalid", "gemini-4-neon")]
    [InlineData(ProviderKind.Ollama, "http://localhost:11434", "custom")]
    [InlineData(ProviderKind.Ollama, "http://localhost:11434/v1/chat", "custom")]
    [InlineData(ProviderKind.OpenAI, "https://dashscope.aliyuncs.com/v1", "unknown")]
    [InlineData(ProviderKind.OpenAI, "https://offline.invalid", "gpt-4o")]
    [InlineData(ProviderKind.Responses, "https://offline.invalid", "text-embedding-3-small")]
    [InlineData(ProviderKind.OpenAI, "local://gguf/example", "custom")]
    [InlineData(ProviderKind.OpenAI, "local://flash", "custom")]
    [InlineData(ProviderKind.OpenAI, "bad", "custom")]
    [InlineData(ProviderKind.OpenAI, "https://offline.invalid", "")]
    [InlineData((ProviderKind)999, "https://offline.invalid", "unknown")]
    public void UnsupportedRoutesNeverChangeExistingDefaults(ProviderKind kind, string url, string model)
    {
        var profile = Primary with { Kind = kind, BaseUrl = url, Model = model };
        Assert.Empty(ChatReasoning.Options(profile));
        Assert.Null(ChatReasoning.Preference(_chat, profile));
        Assert.Same(profile, ChatReasoning.Resolve(_chat, profile));
    }

    [Fact]
    public void ManagedLocalProfilesAndUnsupportedProtocolChangesStayOnTheirDefaults()
    {
        Assert.Empty(ChatReasoning.Options(Primary with { Id = "qwenpaw-local" }));
        Assert.Empty(ChatReasoning.Options(Primary with { KeyVariable = "QWENPAW_LOCAL_SESSION_fixture" }));
        var enabled = Primary with { Kind = ProviderKind.Ollama, Model = "custom" };
        _store.SaveProvider(enabled);
        var chat = _store.SetChatReasoning(_chat, enabled, "low");
        var disabled = enabled with { BaseUrl = "http://localhost:11434" };
        _store.SaveProvider(disabled);
        Assert.Null(ChatReasoning.Preference(chat, disabled));
        Assert.Same(disabled, ChatReasoning.Resolve(chat, disabled));
        Assert.Throws<ArgumentException>(() => _store.SetChatReasoning(chat, disabled, "low"));
        Assert.Equal(_chat, _store.SetChatReasoning(chat, disabled, null));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" inherit")]
    [InlineData("inherit")]
    [InlineData("MAX")]
    [InlineData("max ")]
    [InlineData("none")]
    [InlineData("off")]
    [InlineData("budget")]
    [InlineData("high\n--unsafe")]
    public void OnlyListedExactEffortsMayBeSaved(string value)
    {
        Assert.Throws<ArgumentException>(() => _store.SetChatReasoning(_chat, Primary, value));
        Assert.Equal(_chat, Current);
    }

    [Theory]
    [InlineData("mobile", "mobile")]
    [InlineData("console", "subagent")]
    [InlineData("console", "automation")]
    [InlineData("mail", "chat")]
    [InlineData("acp", "chat")]
    [InlineData("console", "acp")]
    public void ModelRestrictedConversationsCannotChangeReasoning(string channel, string source)
    {
        var chat = ChatSpec.Create("main", channel: channel, source: source);
        _store.SaveChat(chat);
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(chat, Primary, "low"));
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(chat, Primary, null));
        Assert.Equal(chat, _store.GetChat(chat.Id));
    }

    [Theory]
    [InlineData("console", "import-codex")]
    [InlineData("console", "import-qoder")]
    [InlineData("acp", "acp")]
    [InlineData("console", "chat")]
    public void SupportedRoutesRetainTheirPreferencesWhileArchived(string channel, string source)
    {
        var chat = ChatSpec.Create("main", channel: channel, source: source);
        _store.SaveChat(chat);
        var saved = _store.SetChatReasoning(chat, Primary, "low");
        _store.SaveChat(chat with { Archived = true });
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(saved, Primary, "high"));
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(saved, Primary, null));
        Assert.Equal("low", ChatReasoning.Preference(_store.GetChat(saved.Id)!, Primary));
        _store.SaveChat(chat);
        Assert.Equal(saved, _store.GetChat(chat.Id));
    }

    [Fact]
    public void CapDropsOnlyTheOldestEditAndResetDoesNotDisturbOtherChoices()
    {
        var chat = _chat;
        var models = Enumerable.Range(0, ChatReasoning.MaxPreferences + 1)
            .Select(i => Primary with { Model = "m-" + i }).ToArray();
        foreach (var profile in models[..^1])
        {
            _store.SaveProvider(profile);
            chat = _store.SetChatReasoning(chat, profile, "high");
        }
        _store.SaveProvider(models[0]);
        chat = _store.SetChatReasoning(chat, models[0], "medium");
        _store.SaveProvider(models[^1]);
        chat = _store.SetChatReasoning(chat, models[^1], "low");
        Assert.Equal(ChatReasoning.MaxPreferences, Current.ReasoningPreferences!.Length);
        Assert.Equal("medium", ChatReasoning.Preference(Current, models[0]));
        Assert.Null(ChatReasoning.Preference(Current, models[1]));
        Assert.Equal("high", ChatReasoning.Preference(Current, models[2]));
        Assert.Equal("low", ChatReasoning.Preference(Current, models[^1]));
        _store.SetChatReasoning(chat, models[^1], null);
        Assert.Equal(ChatReasoning.MaxPreferences - 1, Current.ReasoningPreferences!.Length);
    }

    [Fact]
    public void CopyOnReadAndWriteAndTupleKeysProtectIndependentSettings()
    {
        var a = Primary with { Id = "a:b", Model = "c" };
        var b = Primary with { Id = "a", Model = "b:c" };
        ChatReasoningPreference[] values = [new(a.Id, a.Model, a.Kind, "low"), new(b.Id, b.Model, b.Kind, "high")];
        var chat = _chat with { ReasoningPreferences = values };
        var copy = chat with { ReasoningPreferences = [.. values] };
        values[0] = values[1];
        chat.ReasoningPreferences![1] = values[0] with { Effort = "medium" };
        Assert.Equal(copy, chat);
        Assert.Equal(copy.GetHashCode(), chat.GetHashCode());
        Assert.Equal("low", ChatReasoning.Preference(chat, a));
        Assert.Equal("high", ChatReasoning.Preference(chat, b));
        Assert.Null(ChatReasoning.Preference(chat, b with { Id = "A" }));
        Assert.Null(ChatReasoning.Preference(chat, a with { Model = "C" }));
        Assert.Throws<InvalidOperationException>(() => _store.SaveChat(chat with
        {
            Id = "other", StorageId = "other", SessionId = "other"
        }));
        _store.SaveChat(chat);
        Assert.Equal(_chat, Current);
        ChatReasoning.Validate(chat);
    }

    [Theory]
    [InlineData("too-many")]
    [InlineData("bad-provider")]
    [InlineData("bad-model")]
    [InlineData("bad-utf16")]
    [InlineData("unsupported-kind")]
    [InlineData("unknown-kind")]
    [InlineData("unsupported-effort")]
    [InlineData("wrong-protocol")]
    [InlineData("duplicate")]
    [InlineData("null-entry")]
    public void InvalidStateCannotBecomePartOfTheChat(string scenario)
    {
        var entry = new ChatReasoningPreference("main-model", "m", ProviderKind.Responses, "high");
        ChatReasoningPreference[] entries = scenario switch
        {
            "too-many" => Enumerable.Range(0, ChatReasoning.MaxPreferences + 1)
                .Select(i => entry with { Model = "m" + i }).ToArray(),
            "bad-provider" => [entry with { ProviderId = new('x', 129) }],
            "bad-model" => [entry with { Model = new('x', 257) }],
            "bad-utf16" => [entry with { Model = "\uD800" }],
            "unsupported-kind" => [entry with { Kind = ProviderKind.Anthropic }],
            "unknown-kind" => [entry with { Kind = (ProviderKind)999 }],
            "unsupported-effort" => [entry with { Effort = "unsafe" }],
            "wrong-protocol" => [entry with { Effort = "off" }],
            "duplicate" => [entry, entry with { Effort = "low" }],
            _ => [null!]
        };
        Assert.Throws<InvalidDataException>(() => ChatReasoning.Validate(_chat with { ReasoningPreferences = entries }));
    }

    [Theory]
    [InlineData("""{"ProviderId":"p","Model":"m","Effort":"low"}""")]
    [InlineData("""{"ProviderId":"p","Model":"m","Kind":0,"Effort":"low","Effort":"high"}""")]
    [InlineData("""{"ProviderId":"p","Model":"m","Kind":0,"Effort":"low","Extra":"unknown"}""")]
    [InlineData("""{"ProviderId":"p","Model":"m","Kind":0,"Effort":null}""")]
    [InlineData("null")]
    [InlineData("[]")]
    public void NewPreferenceFieldsRejectMalformedOrAmbiguousObjects(string entry)
    {
        var old = JsonSerializer.Serialize(_chat);
        string raw = old[..^1] + ",\"ReasoningPreferences\":[" + entry + "]}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ChatSpec>(raw));
    }

    [Fact]
    public void LegacyJsonDeserializesAndOversizedJsonArraysAreRejectedDuringReading()
    {
        var old = JsonSerializer.Serialize(_chat);
        Assert.Equal(_chat, JsonSerializer.Deserialize<ChatSpec>(old));
        var entries = Enumerable.Range(0, ChatReasoning.MaxPreferences + 1)
            .Select(i => new ChatReasoningPreference("p", "m" + i, ProviderKind.Codex, "low"));
        string raw = old[..^1] + ",\"ReasoningPreferences\":" + JsonSerializer.Serialize(entries) + "}";
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ChatSpec>(raw));
        Assert.Equal(_chat, _chat with { ReasoningPreferences = [] });
    }
}
