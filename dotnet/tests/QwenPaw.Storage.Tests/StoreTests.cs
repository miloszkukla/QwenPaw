using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed class StoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-store-");
    private readonly PawStore _store;
    private readonly ChatSpec _chat = ChatSpec.Create("main");

    public StoreTests()
    {
        _store = new PawStore(_root.FullName);
        _store.SaveProvider(new("p", "Local", ProviderKind.OpenAI, "http://localhost:9000/v1", "test"));
        _store.SaveAgent(new("main", "Paw", "Help", "p", DisabledTools: ["shell"]));
        _store.SaveChat(_chat);
    }

    private RunInfo Start(string id = "run")
    {
        var run = new RunInfo(id, _chat.Id, "p", "test", RunState.Running, DateTimeOffset.UtcNow);
        _store.SaveRun(run);
        return run;
    }

    [Fact]
    public void ReopenRecoversPartialThenFinalizesExactlyOnce()
    {
        var run = Start();
        var user = new ChatMessage(Role.User, "Read this", Attachments: [new("file", "text/plain", "eA==")]);
        var draft = new ChatMessage(Role.Assistant, "hel", IsPartial: true);
        _store.Append(_chat.Id, user, run.Id);
        _store.Append(_chat.Id, draft, run.Id);
        draft = draft with { Text = "hello" };
        _store.Append(_chat.Id, draft, run.Id);
        _store.SetSetting("theme", "dark");
        _store.Dispose();

        using var reopened = new PawStore(_root.FullName);
        Assert.Equal("dark", reopened.Setting("theme"));
        Assert.Equal("shell", Assert.Single(Assert.Single(reopened.Agents()).DisabledTools!));
        Assert.Equal(run, Assert.Single(reopened.Runs()));
        Assert.Equal(draft, reopened.History(_chat.Id)[1]);
        var final = draft with { Text = "hello!", IsPartial = false, Reasoning = "done" };
        reopened.Append(_chat.Id, final, run.Id);
        reopened.SaveRun(run with { State = RunState.Completed, EndedAt = DateTimeOffset.UtcNow });
        reopened.Append(_chat.Id, final, run.Id);
        Assert.Throws<InvalidOperationException>(() => reopened.Append(_chat.Id, draft, run.Id));
        Assert.Throws<InvalidOperationException>(() => reopened.Append(_chat.Id, new(Role.User, "stale"), run.Id));
        Assert.Collection(reopened.History(_chat.Id),
            stored => Assert.Equal("eA==", Assert.Single(stored.Attachments!).DataBase64),
            stored => Assert.Equal(final, stored));
    }

    [Fact]
    public void ActiveRunOwnershipSurvivesSecondConnection()
    {
        using var other = new PawStore(_root.FullName);
        var run = Start() with { State = RunState.WaitingForApproval };
        _store.SaveRun(run);
        Assert.Throws<InvalidOperationException>(() => other.SaveRun(run with { Id = "competitor" }));
        Assert.Throws<InvalidOperationException>(() => other.DeleteChat(_chat.Id));
        Assert.Throws<InvalidOperationException>(() => other.DeleteAgent("main"));
        Assert.Throws<InvalidOperationException>(() => other.SaveChat(_chat with { Archived = true }));
        Assert.Throws<InvalidOperationException>(() => other.DeleteProvider("p"));
        var next = ChatSpec.Create("main");
        other.SaveChat(next);
        Assert.Throws<InvalidOperationException>(() => other.Append(next.Id, new(Role.Tool, "wrong chat"), run.Id));
        Assert.Throws<InvalidOperationException>(() => other.SaveRun(run with { ChatId = next.Id }));

        _store.SaveRun(run with { State = RunState.Interrupted });
        other.SaveRun(run with { Id = "competitor" });
        Assert.Throws<InvalidOperationException>(() => _store.SaveRun(run));
        other.SaveRun(run with { Id = "competitor", State = RunState.Cancelled });
        other.DeleteAgent("main");
        Assert.Empty(_store.Runs());
        Assert.Empty(_store.Chats("main", true));
        _store.DeleteProvider("p");
        Assert.Empty(_store.Providers());
    }

    [Fact]
    public void UserChannelAndAgentIsolateExternalSessionIds()
    {
        var external = ChatSpec.Create("main", "inbox", "room", "user", "telegram");
        _store.SaveChat(external);
        _store.SaveChat(ChatSpec.Create("main", "other", "room", "user", "slack"));
        _store.SaveChat(ChatSpec.Create("main", "shared", "room", "visitor", "telegram"));
        _store.SaveAgent(new("second", "Helper", "", "p"));
        _store.SaveChat(ChatSpec.Create("second", "child", "room", "user", "telegram"));
        Assert.Equal(4, _store.Chats("main").Count);
        Assert.Single(_store.Chats("second"));
        Assert.Throws<InvalidOperationException>(() => _store.SaveChat(ChatSpec.Create("main", "collision", "room", "user", "telegram")));
        Assert.Throws<InvalidOperationException>(() => _store.SaveChat(external with { StorageId = "rebind" }));
        Assert.Throws<InvalidOperationException>(() => _store.SaveChat(external with { AgentId = "second" }));
        Assert.Equal(external, _store.GetChat(external.Id));
    }

    [Fact]
    public void ForkRetainsCompleteToolExchangeButDoesNotDoubleCountUsage()
    {
        var run = Start();
        var request = new ChatMessage(Role.User, "What time?");
        var call = new ChatMessage(Role.Assistant, "", [new("call", "get_current_time", "{}")]);
        var output = new ChatMessage(Role.Tool, "04:00", ToolCallId: "call", ToolName: "get_current_time");
        var answer = new ChatMessage(Role.Assistant, "Four");
        foreach (var m in new[] { request, call, output, answer })
            _store.Append(_chat.Id, m, run.Id);
        Assert.Throws<InvalidOperationException>(() => _store.Fork(_chat.Id, answer.Id, "while running"));
        _store.SaveRun(run with { State = RunState.Completed, Usage = new(12, 4, 3) });
        Assert.Throws<InvalidOperationException>(() => _store.Fork(_chat.Id, call.Id, "missing result"));
        Assert.Throws<KeyNotFoundException>(() => _store.Fork(_chat.Id, "wrong", "missing"));
        Assert.Single(_store.Chats("main"));
        var branch = _store.Fork(_chat.Id, output.Id, "Different answer");
        Assert.Equal(_chat.Id, branch.ParentChatId);
        Assert.NotEqual(_chat.StorageId, branch.StorageId);
        Assert.Equal([request.Id, call.Id, output.Id], _store.History(branch.Id).Select(m => m.Id));
        Assert.Empty(_store.Runs(branch.Id));
        _store.Append(branch.Id, new(Role.Assistant, "4 am"));
        Assert.Equal("Four", _store.History(_chat.Id).Last().Text);
        Assert.Equal(new UsageSummary("p", "test", 1, 12, 4, 3), Assert.Single(_store.Usage()));
        _store.DeleteChat(_chat.Id);
        Assert.Equal(4, _store.History(branch.Id).Count);
    }

    [Fact]
    public void SearchIsLiteralUnicodeCaseInsensitiveAndPagedByStableMessage()
    {
        var messages = new[] { "hello", "ŻÓŁW 100%_?", "对话", "four" }
            .Select(text => new ChatMessage(Role.User, text)).ToArray();
        foreach (var message in messages)
            _store.Append(_chat.Id, message);
        var last = _store.HistoryPage(_chat.Id, limit: 2);
        Assert.Equal(messages[2..], last);
        _store.Append(_chat.Id, new(Role.User, "more"));
        Assert.Equal(messages[..2], _store.HistoryPage(_chat.Id, last[0].Id, 2));
        Assert.Empty(_store.Search("main", "100__"));
        Assert.Empty(_store.Search("other", "hello"));
        Assert.Equal(_chat.Id, Assert.Single(_store.Search("main", "żółw 100%_")).Id);
        _store.SaveChat(_chat with { Archived = true });
        Assert.Empty(_store.Search("main", "对话"));
        Assert.Single(_store.Search("main", "对话", true));
        Assert.Empty(_store.Chats("main"));
        Assert.Throws<InvalidOperationException>(() => Start());
        _store.SaveChat(_chat with { Pinned = true });
        _store.SaveChat(ChatSpec.Create("main", "later"));
        Assert.Equal(_chat.Id, _store.Chats("main")[0].Id);
    }

    [Fact]
    public async Task ParallelWritersCommitEveryMessageOnce()
    {
        var messages = Enumerable.Range(0, 60).Select(i => new ChatMessage(Role.User, i.ToString())).ToArray();
        using var other = new PawStore(_root.FullName);
        await Task.WhenAll(new[] { _store, other }.Select(store => Task.Run(() =>
        {
            foreach (var message in messages)
                store.Append(_chat.Id, message);
        }, TestContext.Current.CancellationToken)));
        Assert.Equal(messages, _store.History(_chat.Id));
    }

    [Fact]
    public void DeletionRemovesOnlyTheMatchingChatStateAndAgentGrants()
    {
        var sibling = ChatSpec.Create("main");
        _store.SaveChat(sibling);
        string[] prefixes = ["loops:", "scroll:", "visual-receipt:", "creator-chat:main:"];
        foreach (var prefix in prefixes)
        {
            _store.SetSetting(prefix + _chat.Id, "first");
            _store.SetSetting(prefix + sibling.Id, "second");
        }
        _store.SetSetting("last-chat:main", _chat.Id);
        _store.SetSetting("mail:main", "granted");
        _store.SetSetting("channel:main:feishu", "granted");
        _store.SetSetting("channel:main2:feishu", "unrelated");
        _store.DeleteChat(_chat.Id);
        Assert.Null(_store.Setting("last-chat:main"));
        Assert.Equal("granted", _store.Setting("mail:main"));
        foreach (var prefix in prefixes)
        {
            Assert.Null(_store.Setting(prefix + _chat.Id));
            Assert.Equal("second", _store.Setting(prefix + sibling.Id));
        }
        _store.DeleteAgent("main");
        foreach (var prefix in prefixes) Assert.Null(_store.Setting(prefix + sibling.Id));
        Assert.Null(_store.Setting("mail:main"));
        Assert.Null(_store.Setting("channel:main:feishu"));
        Assert.Equal("unrelated", _store.Setting("channel:main2:feishu"));
    }

    [Fact]
    public void ScrollSequencesRemainStableAndNeverCrossAgentsOrDeletedChats()
    {
        var draft = new ChatMessage(Role.Assistant, "draft", IsPartial: true);
        _store.Append(_chat.Id, draft);
        var first = Assert.Single(_store.Rows(_chat.Id));
        _store.Append(_chat.Id, draft with { Text = "final", IsPartial = false });
        var next = ChatSpec.Create("main");
        _store.SaveChat(next);
        _store.Append(next.Id, new(Role.User, "another chat"));
        _store.Append(_chat.Id, new(Role.User, "next"));
        var tail = Assert.Single(_store.Rows(_chat.Id, first.Seq + 1));
        Assert.Equal("final", Assert.Single(_store.Rows(_chat.Id, first.Seq, first.Seq)).Message.Text);
        Assert.Empty(_store.Rows(next.Id, tail.Seq));
        _store.SetSetting("scroll:" + _chat.Id, "first");
        _store.SetSetting("scroll:" + next.Id, "second");
        _store.DeleteChat(_chat.Id);
        Assert.Null(_store.Setting("scroll:" + _chat.Id));
        Assert.Equal("second", _store.Setting("scroll:" + next.Id));
        _store.Append(next.Id, new(Role.User, "later"));
        Assert.True(_store.Rows(next.Id).Last().Seq > tail.Seq);
        _store.DeleteAgent("main");
        Assert.Null(_store.Setting("scroll:" + next.Id));
    }

    [Fact]
    public void BackupIncludesLiveWalAndRestoresHistoryUsageAndSettingsAtomically()
    {
        var backup = Path.Combine(_root.FullName, "copy.db");
        var run = Start();
        _store.Append(_chat.Id, new(Role.User, "saved"), run.Id);
        _store.SaveRun(run with { State = RunState.Completed, Usage = new(12, 4) });
        var row = Assert.Single(_store.Rows(_chat.Id));
        _store.SetSetting("scroll:" + _chat.Id, row.Seq.ToString());
        _store.Backup(backup);
        Assert.Throws<IOException>(() => _store.Backup(backup));
        Assert.Throws<IOException>(() => _store.Backup(Path.Combine(_root.FullName, "qwenpaw.db-journal")));
        _store.DeleteChat(_chat.Id);
        _store.SetSetting("temporary", "no");
        _store.Restore(backup);
        Assert.Equal(row, Assert.Single(_store.Rows(_chat.Id)));
        Assert.Equal(row.Seq.ToString(), _store.Setting("scroll:" + _chat.Id));
        Assert.Null(_store.Setting("temporary"));
        Assert.Equal(12, Assert.Single(_store.Usage()).InputTokens);
        Assert.False(File.Exists(backup + "-wal"));
        Assert.False(File.Exists(backup + "-shm"));
    }

    [Fact]
    public void RestoreRefusesActiveRunsAndRollsBackOnMalformedRecord()
    {
        var backup = Path.Combine(_root.FullName, "copy.db");
        _store.Append(_chat.Id, new(Role.User, "saved"));
        _store.Backup(backup);
        var run = Start();
        Assert.Throws<InvalidOperationException>(() => _store.Restore(backup));
        _store.SaveRun(run with { State = RunState.Cancelled });
        _store.Append(_chat.Id, new(Role.User, "current"));
        using (var snapshot = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={backup};Pooling=False"))
        {
            snapshot.Open();
            using var command = snapshot.CreateCommand();
            command.CommandText = "UPDATE messages SET payload=json_set(payload,'$.Role','unknown')";
            command.ExecuteNonQuery();
        }
        Assert.Throws<System.Text.Json.JsonException>(() => _store.Restore(backup));
        Assert.Equal("current", _store.History(_chat.Id).Last().Text);
        Assert.Single(_store.Runs());
    }

    [Fact]
    public void UnrelatedDatabaseIsRejectedBeforeAnyWrite()
    {
        var other = Path.Combine(_root.FullName, "other");
        Directory.CreateDirectory(other);
        var path = Path.Combine(other, "qwenpaw.db");
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE unrelated (id INTEGER)";
            command.ExecuteNonQuery();
        }
        var original = File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => new PawStore(other));
        Assert.Throws<InvalidDataException>(() => _store.Restore(path));
        Assert.Equal(original, File.ReadAllBytes(path));
        Assert.Single(_store.Chats("main"));
    }

    [Fact]
    public void RestoringIntoAnEmptyDatabasePreservesDeletedScrollSequenceWatermark()
    {
        _store.Append(_chat.Id, new(Role.User, "old"));
        var deleted = Assert.Single(_store.Rows(_chat.Id)).Seq;
        _store.DeleteChat(_chat.Id);
        var path = Path.Combine(_root.FullName, "copy.db");
        _store.Backup(path);
        using var fresh = new PawStore(Path.Combine(_root.FullName, "fresh"));
        fresh.Restore(path);
        var next = ChatSpec.Create("main");
        fresh.SaveChat(next);
        fresh.Append(next.Id, new(Role.User, "new"));
        Assert.True(Assert.Single(fresh.Rows(next.Id)).Seq > deleted);
    }

    [Fact]
    public async Task ConcurrentInitializationAndAdmissionHaveOneWinner()
    {
        string directory = Path.Combine(_root.FullName, "race");
        var writers = Enumerable.Range(0, 4).Select(i => Task.Run(() =>
        {
            using var store = new PawStore(directory);
            store.SaveProvider(new("p", "Local", ProviderKind.OpenAI, "http://localhost:9000/v1", "test"));
            store.SaveAgent(new("main", "Paw", "Help", "p"));
            store.SaveChat(_chat);
            try
            {
                store.SaveRun(new(i.ToString(), _chat.Id, "p", "test", RunState.Running, DateTimeOffset.UtcNow));
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }, TestContext.Current.CancellationToken));
        Assert.Single(await Task.WhenAll(writers), succeeded => succeeded);
        using var verification = new PawStore(directory);
        Assert.Single(verification.Runs());
    }

    public void Dispose()
    {
        _store.Dispose();
        _root.Delete(true);
    }
}
