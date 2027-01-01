using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private SessionSnapshot Session(ChatSpec chat) => _host.Store.GetSession(chat.AgentId, chat.Id, Token)!;

    [Fact]
    public async Task SessionDirectoryBatchPreservesRowOrderingAndOnlyRemovesConfirmedIdleConversations()
    {
        _host.SaveAgent(new("editor", "Editor", "", "codex"), create: true);
        var first = _host.CreateChat("default", "remove");
        var archived = await _host.ArchiveConversationAsync(_host.CreateChat("default").Id, true);
        var retained = _host.CreateChat("default", "not selected");
        var stale = _host.CreateChat("default", "changed");
        var gone = _host.CreateChat("default", "already gone");
        var busy = _host.CreateChat("default", "busy");
        var wrong = _host.CreateChat("editor", "other agent");
        var selected = new[] { first, stale, gone, busy, wrong, archived }.Select(Session).ToArray();
        _host.Store.Append(stale.Id, new(Role.User, "new message"));
        _host.Store.DeleteChat(gone.Id);
        using var lease = _host.Runtime.ReserveIdle(busy.Id);
        var results = await _host.DeleteSessionsAsync("default", selected, Token);
        Assert.Equal(selected.Select(x => x.Chat.Id), results.Select(x => x.ChatId));
        Assert.Equal([SessionDeleteStatus.Deleted, SessionDeleteStatus.Changed, SessionDeleteStatus.Missing,
            SessionDeleteStatus.Busy, SessionDeleteStatus.WrongAgent, SessionDeleteStatus.Deleted],
            results.Select(r => r.Status));
        Assert.All(results, row => Assert.False(row.CleanupIncomplete));
        Assert.Equal([first.Id, archived.Id], results.Where(r => r.Deleted).Select(r => r.ChatId));
        Assert.Null(_host.Store.GetChat(first.Id));
        Assert.Null(_host.Store.GetChat(archived.Id));
        Assert.Equal("new message", Assert.Single(_host.Store.History(stale.Id)).Text);
        foreach (var chat in new[] { busy, wrong, retained }) Assert.Equal(chat, _host.Chat(chat.Id));
    }

    [Fact]
    public async Task SessionDirectoryRenameArchiveAndRestoreRejectStaleMetadataAndRetainTheOwner()
    {
        var chat = _host.CreateChat("default", "before");
        var before = Session(chat);
        Assert.Equal(SessionConflict.WrongAgent, Assert.Throws<SessionConflictException>(() =>
            _host.RenameSession("wrong", before, "unsafe")).Reason);
        Assert.Equal(SessionConflict.WrongAgent, (await Assert.ThrowsAsync<SessionConflictException>(() =>
            _host.SetSessionArchivedAsync("wrong", before, true))).Reason);
        var updated = _host.RenameSession("default", before, "  Confirmed 🗂️  ");
        Assert.Equal(chat with { Name = "Confirmed 🗂️" }, updated);
        Assert.Equal(SessionConflict.Changed, Assert.Throws<SessionConflictException>(() =>
            _host.RenameSession("default", before, "outdated")).Reason);
        Assert.Equal(SessionConflict.Changed, (await Assert.ThrowsAsync<SessionConflictException>(() =>
            _host.SetSessionArchivedAsync("default", before, true))).Reason);

        var active = Session(chat);
        _host.Store.SetSetting("cloud-tools:" + chat.Id, "bound");
        _host.Store.SetSetting("cloud-session:" + chat.Id, "bound");
        var archived = await _host.SetSessionArchivedAsync("default", active, true);
        Assert.True(archived.Archived);
        Assert.Null(_host.Store.Setting("cloud-tools:" + chat.Id));
        Assert.Null(_host.Store.Setting("cloud-session:" + chat.Id));
        Assert.Empty(_host.Store.ListSessions(new("default"), Token).Rows);
        var selected = Assert.Single(_host.Store.ListSessions(new("default", Archived: true), Token).Rows);
        Assert.Equal(archived, selected.Chat);
        Assert.Throws<InvalidOperationException>(() => _host.RenameSession("default", selected, "hidden"));
        var restored = await _host.SetSessionArchivedAsync("default", selected, false);
        Assert.False(restored.Archived);
        Assert.Equal(updated.Name, restored.Name);
        Assert.Equal(chat.StorageId, restored.StorageId);
        Assert.Equal(SessionDeleteStatus.Changed, Assert.Single(await _host.DeleteSessionsAsync(
            "default", [selected], Token)).Status);
        Assert.Equal(restored, _host.Chat(chat.Id));
    }

    [Fact]
    public void SessionDirectoryNamesAreSingleLineAndLimitedToTwoHundredCodeUnits()
    {
        var chat = _host.CreateChat("default");
        var row = Session(chat);
        foreach (var name in new[] { "", "   ", "a\nb", "one\u2028two", "a\0b", "\ud800", new string('a', 201) })
            Assert.ThrowsAny<ArgumentException>(() => _host.RenameSession("default", row, name));
        string valid = new('я', 200);
        Assert.Equal(valid, _host.RenameSession("default", row, valid).Name);
    }

    [Fact]
    public async Task SessionDirectoryLimitsAndDuplicateSelectionAreCheckedBeforeAnyDelete()
    {
        var rows = new List<SessionSnapshot>();
        for (int i = 0; i < 101; ++i) rows.Add(Session(_host.CreateChat("default", $"session-{i}")));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _host.DeleteSessionsAsync("default", [], Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _host.DeleteSessionsAsync("default", rows, Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _host.DeleteSessionsAsync("default", [rows[0], rows[1], rows[0]], Token));
        await Assert.ThrowsAsync<ArgumentException>(() => _host.DeleteSessionsAsync("default", [rows[0], null!], Token));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _host.DeleteSessionsAsync("default", [rows[0]], stop.Token));
        Assert.Equal(101, _host.Store.Chats("default").Count);
        var results = await _host.DeleteSessionsAsync("default", rows.Take(100).ToArray(), Token);
        Assert.Equal(100, results.Count);
        Assert.All(results, row => Assert.True(row.Deleted && !row.CleanupIncomplete, row.Message));
        Assert.Equal(rows[100].Chat, Assert.Single(_host.Store.Chats("default")));
    }

    [Fact]
    public async Task SessionDirectoryHonorsLeasesAndBackgroundToolsAcrossHosts()
    {
        var chat = _host.CreateChat("default");
        var row = Session(chat);
        await using var other = new PawHost(_root.FullName, _loop);
        Assert.Equal(row, other.Store.GetSession("default", chat.Id, Token));
        using (other.Runtime.ReserveIdle(chat.Id))
        {
            Assert.Throws<ChatBusyException>(() => _host.RenameSession("default", row, "unsafe"));
            await Assert.ThrowsAsync<ChatBusyException>(() => _host.SetSessionArchivedAsync("default", row, true));
            Assert.Equal(SessionDeleteStatus.Busy,
                Assert.Single(await _host.DeleteSessionsAsync("default", [row], Token)).Status);
        }
        using (WorkspaceLease.Acquire(_root.FullName, "default", exclusive: true))
        {
            Assert.Equal(SessionDeleteStatus.Busy,
                Assert.Single(await _host.DeleteSessionsAsync("default", [row], Token)).Status);
        }

        other.Inbox.BeginTask(chat, chat, "running tool", metadata: JsonSerializer.SerializeToElement(new { kind = "tool" }));
        Assert.True(_host.Inbox.HasToolTask(chat, runningOnly: true));
        Assert.Equal(SessionConflict.Busy, Assert.Throws<SessionConflictException>(() =>
            _host.RenameSession("default", row, "unsafe")).Reason);
        Assert.Equal(SessionConflict.Busy, (await Assert.ThrowsAsync<SessionConflictException>(() =>
            _host.SetSessionArchivedAsync("default", row, true))).Reason);
        Assert.Equal(SessionDeleteStatus.Busy,
            Assert.Single(await _host.DeleteSessionsAsync("default", [row], Token)).Status);
        Assert.Equal(chat, _host.Chat(chat.Id));
    }

    [Fact]
    public async Task SessionDirectoryMidBatchCancellationFinishesCleanupAndSkipsTheNextRow()
    {
        var first = Session(_host.CreateChat("default", "remove"));
        var next = Session(_host.CreateChat("default", "retain"));
        _host.Proactive.Configure("default", first.Chat.Id, true);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Token);
        // Hold the existing journal gate on this thread until the first database deletion commits.
        // Another thread finishes that row's cleanup after cancellation. No sleeps or test-only host hooks.
        using var gate = new Mutex(false, "QwenPaw.Proactive.Journal.v1", ProfileSynchronization.Scope);
        Task<IReadOnlyList<SessionDeleteResult>> batch;
        Assert.True(gate.WaitOne(TimeSpan.FromSeconds(5)));
        try
        {
            batch = Task.Run(() => _host.DeleteSessionsAsync("default", [first, next], stop.Token), Token);
            Assert.True(SpinWait.SpinUntil(() => _host.Store.GetChat(first.Chat.Id) == null, TimeSpan.FromSeconds(5)));
            stop.Cancel();
        }
        finally { gate.ReleaseMutex(); }
        var results = await batch.WaitAsync(Token);
        Assert.True(results[0].Deleted);
        Assert.False(results[0].CleanupIncomplete);
        Assert.Equal(0, _host.Proactive.Clear("default", first.Chat.Id));
        Assert.Equal(SessionDeleteStatus.Cancelled, results[1].Status);
        Assert.Equal(next.Chat, _host.Chat(next.Chat.Id));
    }

    [Fact]
    public async Task SessionDirectoryCompetingOwnersCannotBothReportDeletion()
    {
        var chat = _host.CreateChat("default");
        var selected = Session(chat);
        await using var other = new PawHost(_root.FullName, _loop);
        var first = other.DeleteSessionsAsync("default", [selected], Token);
        var second = _host.DeleteSessionsAsync("default", [selected], Token);
        var outcomes = (await Task.WhenAll(first, second)).Select(Assert.Single).ToArray();
        Assert.Single(outcomes, row => row.Deleted);
        Assert.Single(outcomes, row => row.Status is SessionDeleteStatus.Busy or SessionDeleteStatus.Missing);
        Assert.Null(_host.Store.GetChat(chat.Id));
    }
}
