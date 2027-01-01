using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class SessionDirectoryTests
{
    [Fact]
    public void SameLengthPartialEditInAnEarlierMessageInvalidatesEveryReviewedMutationAcrossStores()
    {
        var chat = Chat("one");
        _store.SaveChat(chat with { UpdatedAt = DateTimeOffset.MaxValue });
        var draft = new ChatMessage(Role.Assistant, "abcd", IsPartial: true);
        _store.Append(chat.Id, draft);
        _store.Append(chat.Id, new(Role.User, "later"));
        var before = Assert.Single(List(new("one")).Rows);
        long seq = _store.GetMessage(chat.Id, draft.Id)!.Seq;
        Assert.Equal(2, before.MessageCount);
        Assert.False(before.Running);
        Assert.Equal(64, before.Revision.Length);
        using var other = new PawStore(_root.FullName);
        Assert.Equal(before, other.GetSession("one", chat.Id, Token));
        other.Append(chat.Id, draft with { Text = "efgh" });
        var after = Snapshot(chat);
        Assert.Equal(before.Chat, after.Chat);
        Assert.Equal(before.MessageCount, after.MessageCount);
        Assert.Equal(seq, _store.GetMessage(chat.Id, draft.Id)!.Seq);
        Assert.NotEqual(before.Revision, after.Revision);
        Assert.Equal(after.Revision, other.GetSession("one", chat.Id, Token)!.Revision);
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.RenameSession("one", before, "wrong")).Reason);
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.SetSessionArchived("one", before, true)).Reason);
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("one", before)).Reason);
        Assert.Equal("efgh", _store.GetMessage(chat.Id, draft.Id)!.Message.Text);
        Assert.Equal("later", _store.History(chat.Id).Last().Text);
        var renamed = _store.RenameSession("one", after, "  chosen  ");
        Assert.Equal("chosen", renamed.Name);
        Assert.Equal(after.Chat with { Name = "chosen" }, renamed);
    }

    [Fact]
    public async Task TransactionChecksFullTranscriptAfterSuccessfulPreflightAndBindsReceivedFiles()
    {
        var chat = Chat("test");
        _store.Append(chat.Id, new(Role.User, "same length A"));
        string key = "delivery:" + chat.Id;
        _store.SetSetting(key, "old");
        var selected = Snapshot(chat);
        Assert.Equal(selected.Chat, await _store.VerifySessionAsync("one", selected, Token));

        // Simulate an independent writer replacing a settled row, without touching its ID or the chat.
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "qwenpaw.db"),
            Pooling = false
        }.ToString()))
        {
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE messages SET payload=json_set(payload,'$.Text','same length B')";
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("one", selected, "old")).Reason);
        Assert.Equal("old", _store.Setting(key));
        Assert.Equal("same length B", Assert.Single(_store.History(chat.Id)).Text);
        var current = Snapshot(chat);
        _store.SetSetting(key, "new");
        Assert.NotEqual(current.Revision, Snapshot(chat).Revision);
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("one", current, "new")).Reason);
        var latest = Snapshot(chat);
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("one", latest, "old")).Reason);
        Assert.Equal("new", _store.Setting(key));
        _store.DeleteSession("one", latest, "new");
        Assert.Null(_store.Setting(key));
        Assert.Null(_store.GetChat(chat.Id));
    }

    [Fact]
    public void RevisionsSurviveRestartAndUnrelatedWritesButDoNotTransferAcrossProfiles()
    {
        var chat = Chat("stable");
        var file = new Attachment("file", "application/octet-stream", new string('A', 1024 * 1024));
        var message = new ChatMessage(Role.User, "body", Attachments: [file]);
        _store.Append(chat.Id, message);
        var stamp = Snapshot(chat);
        var unrelated = Chat("second");
        _store.Append(unrelated.Id, new(Role.User, "unrelated"));
        _store.SetSetting("theme", "night");
        Assert.Equal(stamp, Assert.Single(List(new("one", Name: "Title")).Rows, x => x.Chat.Id == chat.Id));
        _store.Dispose();
        using var reopened = new PawStore(_root.FullName);
        Assert.Equal(stamp, reopened.GetSession("one", chat.Id, Token));
        var copy = Directory.CreateDirectory(Path.Combine(_root.FullName, "copy")).FullName;
        reopened.Backup(Path.Combine(copy, "qwenpaw.db"));
        using var second = new PawStore(copy);
        var other = second.GetSession("one", chat.Id, Token)!;
        Assert.Equal(stamp.Chat, other.Chat);
        Assert.NotEqual(stamp.Revision, other.Revision);
        Assert.Equal(SessionConflict.Changed,
            Assert.Throws<SessionConflictException>(() => second.DeleteSession("one", stamp)).Reason);
    }

    [Fact]
    public void NewlyStartedAndSettledRunsInvalidateReviewWithoutNeedingAMessage()
    {
        var chat = Chat("busy");
        var before = Snapshot(chat);
        var run = new RunInfo("run", chat.Id, "p", "test", RunState.Running, DateTimeOffset.UtcNow);
        _store.SaveRun(run);
        Assert.True(Snapshot(chat).Running);
        _store.SaveRun(run with { State = RunState.WaitingForApproval });
        Assert.True(Assert.Single(List(new("one")).Rows).Running);
        Assert.Equal(SessionConflict.Busy, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("one", before)).Reason);
        _store.SaveRun(run with { State = RunState.Cancelled, EndedAt = DateTimeOffset.UtcNow });
        Assert.False(Snapshot(chat).Running);
        Assert.NotEqual(before.Revision, Snapshot(chat).Revision);
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.RenameSession("one", before, "stale")).Reason);
        Assert.Empty(_store.History(chat.Id));
        _store.DeleteSession("one", Snapshot(chat));
        Assert.Empty(_store.Runs());
    }

    [Fact]
    public void WrongOwnersMissingRowsAndAlteredMetadataAreNotValidReviews()
    {
        var chat = Chat("first");
        var before = Snapshot(chat);
        Assert.Equal(SessionConflict.WrongAgent, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("two", before)).Reason);
        Assert.Equal(SessionConflict.Missing, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("two", before with { Chat = chat with { AgentId = "two" } })).Reason);
        foreach (var changed in new[]
        {
            before with { Chat = chat with { Name = "pretend" } }, before with { MessageCount = 9 },
            before with { Running = true }, before with { Revision = "fabricated" }
        })
            Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
                _store.DeleteSession("one", changed)).Reason);
        _store.SaveChat(chat with { Pinned = true });
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("one", before)).Reason);
        _store.DeleteChat(chat.Id);
        Assert.Equal(SessionConflict.Missing, Assert.Throws<SessionConflictException>(() =>
            _store.DeleteSession("one", before)).Reason);
    }
}
