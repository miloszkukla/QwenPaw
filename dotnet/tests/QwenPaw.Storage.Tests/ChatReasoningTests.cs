using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class ChatReasoningTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly ProviderProfile Primary = new("main-model", "Primary", ProviderKind.Responses,
        "https://offline.invalid/v1", "gpt-6.3-astra", ReasoningEffort: "max", ServiceTier: "fast", TopP: 0.9);
    private static readonly ProviderProfile Other = new("other-model", "Other", ProviderKind.OpenAI,
        "https://offline.invalid/v1", "gpt-6.3-astra", ReasoningEffort: "medium");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-reasoning-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main", "Original");

    public ChatReasoningTests()
    {
        _store = new(_root.FullName);
        _store.SaveProvider(Primary);
        _store.SaveProvider(Other);
        _store.SaveAgent(new("main", "Main", "", Primary.Id));
        _store.SaveAgent(new("other", "Other", "", Primary.Id));
        _store.SaveChat(_chat);
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(recursive: true);
    }

    private ChatSpec Current => Assert.IsType<ChatSpec>(_store.GetChat(_chat.Id));

    [Fact]
    public void ReloadAndResetKeepTheProfileAndAllChatMetadataIntact()
    {
        Assert.Null(Current.ReasoningPreferences);
        Assert.DoesNotContain("ReasoningPreferences", JsonSerializer.Serialize(Current));
        var selected = _store.SetChatReasoning(_chat, Primary, "low");
        Assert.Equal(_chat with { ReasoningPreferences = [new(Primary.Id, Primary.Model, Primary.Kind, "low")] }, selected);
        Assert.Equal(Primary with { ReasoningEffort = "low" }, ChatReasoning.Resolve(selected, Primary));
        Assert.Equal(Primary, _store.Providers().Single(p => p.Id == Primary.Id));
        Assert.Same(Other, ChatReasoning.Resolve(selected, Other));
        Assert.Null(selected.ProviderId);
        using var second = new PawStore(_root.FullName);
        var reloaded = second.GetChat(selected.Id)!;
        Assert.Equal(selected, reloaded);
        Assert.Equal(selected.GetHashCode(), reloaded.GetHashCode());
        Assert.Equal(selected, JsonSerializer.Deserialize<ChatSpec>(JsonSerializer.Serialize(selected)));
        var web = JsonSerializerOptions.Web;
        Assert.Equal(selected, JsonSerializer.Deserialize<ChatSpec>(JsonSerializer.Serialize(selected, web), web));
        var cleared = second.SetChatReasoning(reloaded, Primary, null);
        Assert.Equal(_chat, cleared);
        Assert.Null(Current.ReasoningPreferences);
        Assert.Same(Primary, ChatReasoning.Resolve(cleared, Primary));
        Assert.Equal(_chat, second.SetChatReasoning(cleared, Primary, null));
    }

    [Fact]
    public void PreferencesSurvivePinChangesWithoutWritingAProfileOrPinningTheDefault()
    {
        var main = _store.SetChatReasoning(_chat, Primary, "high");
        var pinned = _store.SetChatProvider(main, Other);
        Assert.Equal("medium", ChatReasoning.Resolve(pinned, Other).ReasoningEffort);
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(pinned, Primary, "low"));
        var changed = _store.SetChatReasoning(pinned, Other, "low");
        Assert.Equal(Other.Id, changed.ProviderId);
        Assert.Equal("low", ChatReasoning.Preference(changed, Other));
        var unpinned = _store.SetChatProvider(changed, null);
        Assert.Null(unpinned.ProviderId);
        Assert.Equal("high", ChatReasoning.Preference(unpinned, Primary));
        var cleared = _store.SetChatReasoning(unpinned, Primary, null);
        Assert.Null(ChatReasoning.Preference(cleared, Primary));
        Assert.Equal("low", ChatReasoning.Preference(cleared, Other));
        Assert.Equal("low", ChatReasoning.Resolve(_store.SetChatProvider(cleared, Other), Other).ReasoningEffort);
        Assert.Equal([Primary, Other], _store.Providers());
    }

    [Fact]
    public void ModelAndTransportChangesUnderTheSameProviderIdCannotReuseOneAnothersEffort()
    {
        var first = _store.SetChatReasoning(_chat, Primary, "high");
        var changed = Primary with { Model = "other", ReasoningEffort = "low" };
        _store.SaveProvider(changed);
        Assert.Same(changed, ChatReasoning.Resolve(Current, changed));
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(first, Primary, "medium"));
        var second = _store.SetChatReasoning(first, changed, "medium");
        var switched = changed with { Kind = ProviderKind.OpenAI };
        _store.SaveProvider(switched);
        Assert.Same(switched, ChatReasoning.Resolve(second, switched));
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(second, changed, "high"));
        var third = _store.SetChatReasoning(second, switched, "high");
        Assert.Equal(3, third.ReasoningPreferences!.Length);
        _store.SaveProvider(Primary with { ReasoningEffort = "medium" });
        Assert.Equal("high", ChatReasoning.Preference(Current, Primary));
        Assert.Equal("medium", ChatReasoning.Preference(Current, changed));
        Assert.Equal("high", ChatReasoning.Preference(Current, switched));
        var reset = _store.SetChatReasoning(third, Primary, null);
        var live = _store.Providers().First(p => p.Id == Primary.Id);
        Assert.Equal("medium", ChatReasoning.Resolve(reset, live).ReasoningEffort);
    }

    [Fact]
    public void UnpinnedChatFollowsTheAgentAndRejectsAnOldModelOrEndpoint()
    {
        var first = _store.SetChatReasoning(_chat, Primary, "low");
        _store.SaveAgent(_store.GetAgent(_chat.AgentId)! with { ProviderId = Other.Id });
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(first, Primary, "high"));
        var other = _store.SetChatReasoning(first, Other, "high");
        Assert.Null(other.ProviderId);
        Assert.Equal("low", ChatReasoning.Preference(other, Primary));
        Assert.Equal("high", ChatReasoning.Preference(other, Other));
        _store.SaveProvider(Other with { BaseUrl = "https://another.invalid/v1" });
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(other, Other, "low"));
        Assert.Equal(other, Current);
    }

    [Fact]
    public void StaleRenamePinArchiveAndAStaleResetCannotOverwriteNewerPreferences()
    {
        using var second = new PawStore(_root.FullName);
        var first = _store.SetChatReasoning(_chat, Primary, "low");
        var latest = second.SetChatReasoning(first, Primary, "high");
        _store.SaveChat(first with { Name = "Renamed", Pinned = true, Archived = true });
        Assert.Equal(latest with { Name = "Renamed", Pinned = true, Archived = true }, Current);
        _store.SaveChat(_chat with { Name = "Restored" });
        var detailed = _store.UpdateChatDetails(first, pinned: true, changeGroup: true, groupId: "work");
        Assert.Equal("high", ChatReasoning.Preference(detailed, Primary));
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(first, Primary, null));
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(first, Primary, "medium"));
        Assert.Equal(detailed, _store.SetChatReasoning(first, Primary, "high"));
        var saved = second.SetChatReasoning(latest, Primary, "medium");
        Assert.Equal(detailed with { ReasoningPreferences = saved.ReasoningPreferences }, saved);
        var cleared = _store.SetChatReasoning(saved, Primary, null);
        _store.SaveChat(first with { Name = "Stale edit" });
        Assert.Null(Current.ReasoningPreferences);
        Assert.Null(cleared.ReasoningPreferences);
    }

    [Fact]
    public void EditingOneModelFromAStaleSnapshotPreservesUnrelatedNewChoices()
    {
        _store.SetChatReasoning(_chat, Primary, "low");
        var replacement = Primary with { Model = "alternate" };
        _store.SaveProvider(replacement);
        var updated = _store.SetChatReasoning(_chat, replacement, "high");
        Assert.Equal("low", ChatReasoning.Preference(updated, Primary));
        Assert.Equal("high", ChatReasoning.Preference(updated, replacement));
        var pinned = _store.SetChatProvider(_chat, Other);
        Assert.Equal(updated.ReasoningPreferences, pinned.ReasoningPreferences);
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(updated, Other, "medium"));
    }

    [Fact]
    public void AgentIdentityChatIdentityAndForksRemainSeparate()
    {
        var sibling = ChatSpec.Create("main");
        var foreign = ChatSpec.Create("other", sessionId: _chat.SessionId);
        _store.SaveChat(sibling);
        _store.SaveChat(foreign);
        var message = new ChatMessage(Role.User, "Hello");
        _store.Append(_chat.Id, message);
        var original = _store.SetChatReasoning(Current, Primary, "low");
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(original with { AgentId = foreign.AgentId }, Primary, null));
        Assert.Throws<InvalidOperationException>(() => _store.SetChatReasoning(original with { StorageId = sibling.StorageId }, Primary, null));
        Assert.Null(_store.GetChat(sibling.Id)!.ReasoningPreferences);
        Assert.Null(_store.GetChat(foreign.Id)!.ReasoningPreferences);
        var fork = _store.Fork(original.Id, message.Id, "Branch");
        Assert.Null(fork.ReasoningPreferences);
        _store.SetChatReasoning(foreign, Primary, "high");
        _store.SetChatReasoning(fork, Primary, "medium");
        Assert.Equal("low", ChatReasoning.Preference(Current, Primary));
    }

    [Theory]
    [InlineData(RunState.Running)]
    [InlineData(RunState.WaitingForApproval)]
    public void ActiveAndWaitingRunsBlockNewChoicesAndResetAcrossHosts(RunState state)
    {
        var chat = _store.SetChatReasoning(_chat, Primary, "low");
        var run = new RunInfo("running", chat.Id, Primary.Id, Primary.Model, state, DateTimeOffset.UtcNow);
        _store.SaveRun(run);
        using var other = new PawStore(_root.FullName);
        Assert.Throws<InvalidOperationException>(() => other.SetChatReasoning(chat, Primary, "high"));
        Assert.Throws<InvalidOperationException>(() => other.SetChatReasoning(chat, Primary, null));
        Assert.Equal(chat, Current);
        _store.SaveRun(run with { State = RunState.Completed });
        Assert.Equal(_chat, other.SetChatReasoning(chat, Primary, null));
    }

    [Fact]
    public async Task SimultaneousDifferentEditsHaveASingleWinnerAcrossConnections()
    {
        using var other = new PawStore(_root.FullName);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string?> Edit(PawStore store, string effort)
        {
            await start.Task.WaitAsync(Token);
            try { return ChatReasoning.Preference(store.SetChatReasoning(_chat, Primary, effort), Primary); }
            catch (InvalidOperationException) { return null; }
        }
        var a = Edit(_store, "medium");
        var b = Edit(other, "high");
        start.SetResult();
        var results = await Task.WhenAll(a, b);
        Assert.Equal(Assert.Single(results.OfType<string>()), ChatReasoning.Preference(Current, Primary));
    }

    [Fact]
    public void EditingAChatDoesNotDropUnknownFieldsFromAnOlderPayload()
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "qwenpaw.db"), Pooling = false, Mode = SqliteOpenMode.ReadWrite
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "UPDATE chats SET payload = json_set(payload, '$.LegacyField', 'kept') WHERE id = $id";
        command.Parameters.AddWithValue("$id", _chat.Id);
        command.ExecuteNonQuery();
        command.CommandText = "SELECT payload FROM chats WHERE id = $id";
        var changed = _store.SetChatReasoning(_chat, Primary, "low");
        Assert.Contains("kept", (string)command.ExecuteScalar()!);
        _store.SetChatReasoning(changed, Primary, null);
        var raw = (string)command.ExecuteScalar()!;
        Assert.Contains("kept", raw);
        Assert.DoesNotContain(nameof(ChatSpec.ReasoningPreferences), raw);
    }
}
