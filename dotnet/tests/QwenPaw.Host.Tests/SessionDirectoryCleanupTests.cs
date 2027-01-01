using System.Text;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using QwenPaw.Storage;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private sealed record SessionResources(SessionSnapshot Snapshot, string AdvisorPath, string CopyId, string CopyPath);

    private async Task<SessionResources> PrepareSessionResourcesAsync()
    {
        var chat = _host.CreateChat("default", "A reviewed chat");
        await _host.Workspace(chat.AgentId).WriteTextAsync("report.md", "reviewed evidence", Token);
        _host.EnableMediaTools(chat.AgentId, true);
        var delivery = await RunFileAsync(chat, SendFile());
        Assert.False(delivery.IsError, delivery.Text);
        var copy = Assert.Single(_host.ReceivedFiles(chat.Id));
        var file = Assert.Single(Directory.GetFiles(Path.Combine(_root.FullName, "received"), "*", SearchOption.AllDirectories));
        _host.Proactive.Configure(chat.AgentId, chat.Id, true);
        _host.SaveAdvice("default", new(true));
        _host.AdvisorCommand(chat, "on");
        var advisor = _host.ActiveAdvisor(chat)!;
        advisor.Reset();
        Assert.True(File.Exists(advisor.TranscriptPath));
        _host.Store.SetSetting("scroll:" + chat.Id, "session-state");
        _host.Store.SetSetting("last-chat:" + chat.AgentId, chat.Id);
        return new(Session(chat), advisor.TranscriptPath, copy.Id, file);
    }

    private async Task CheckSessionResourcesAsync(SessionResources prepared)
    {
        var chat = prepared.Snapshot.Chat;
        Assert.NotNull(_host.Store.GetChat(chat.Id));
        Assert.True(_host.Proactive.Status(chat.AgentId, chat.Id).Enabled);
        Assert.NotNull(_host.ActiveAdvisor(chat));
        Assert.True(File.Exists(prepared.AdvisorPath));
        Assert.True(File.Exists(prepared.CopyPath));
        Assert.Equal("reviewed evidence", Encoding.UTF8.GetString(await _host.ReadReceivedAsync(chat.Id, prepared.CopyId, Token)));
        Assert.Equal("session-state", _host.Store.Setting("scroll:" + chat.Id));
        Assert.Equal(chat.Id, _host.Store.Setting("last-chat:" + chat.AgentId));
    }

    private void CheckSessionRemoval(SessionResources prepared)
    {
        var chat = prepared.Snapshot.Chat;
        Assert.Null(_host.Store.GetChat(chat.Id));
        Assert.Empty(_host.Store.History(chat.Id));
        Assert.Null(_host.ActiveAdvisor(chat));
        Assert.False(File.Exists(prepared.AdvisorPath));
        Assert.False(File.Exists(prepared.CopyPath));
        Assert.Null(_host.Store.Setting("scroll:" + chat.Id));
        Assert.Null(_host.Store.Setting("delivery:" + chat.Id));
        Assert.Null(_host.Store.Setting("last-chat:" + chat.AgentId));
    }

    [Fact]
    public async Task SessionDirectoryStaleReviewKeepsReceivedFilesPrivateAdvisorAndProactiveState()
    {
        var resources = await PrepareSessionResourcesAsync();
        var snapshot = resources.Snapshot;
        var chat = snapshot.Chat;
        await _host.Store.VerifySessionAsync("default", snapshot, Token);
        using var other = new PawStore(_root.FullName);
        other.Append(chat.Id, new(Role.User, "late arrival"));
        var result = Assert.Single(await _host.DeleteSessionsAsync("default", [snapshot], Token));
        Assert.Equal(SessionDeleteStatus.Changed, result.Status);
        Assert.False(result.CleanupIncomplete);
        await CheckSessionResourcesAsync(resources);
        Assert.Equal("late arrival", _host.Store.History(chat.Id).Last().Text);
        var current = Session(chat);
        Assert.True(Assert.Single(await _host.DeleteSessionsAsync("default", [current], Token)).Deleted);
        CheckSessionRemoval(resources);
        Assert.Equal(0, _host.Proactive.Clear("default", chat.Id));
    }

    [Fact]
    public async Task SessionDirectoryRollbackAfterPreflightNeverCleansAnyResources()
    {
        var resources = await PrepareSessionResourcesAsync();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root.FullName, "qwenpaw.db"),
            Pooling = false
        }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_delete BEFORE DELETE ON chats BEGIN
                SELECT RAISE(ABORT, 'synthetic private failure');
            END
            """;
        command.ExecuteNonQuery();
        var result = Assert.Single(await _host.DeleteSessionsAsync("default", [resources.Snapshot], Token));
        Assert.Equal(SessionDeleteStatus.Failed, result.Status);
        Assert.DoesNotContain("private failure", result.Message);
        Assert.False(result.CleanupIncomplete);
        await CheckSessionResourcesAsync(resources);
        Assert.Equal(resources.Snapshot.Revision, Session(resources.Snapshot.Chat).Revision);
        command.CommandText = "DROP TRIGGER reject_delete";
        command.ExecuteNonQuery();
        var retry = Assert.Single(await _host.DeleteSessionsAsync("default", [resources.Snapshot], Token));
        Assert.True(retry.Deleted, retry.Message);
        Assert.False(retry.CleanupIncomplete);
        CheckSessionRemoval(resources);
    }

    [Fact]
    public async Task SessionDirectoryPostCommitWarningStillCleansIndependentFilesAndAdvisor()
    {
        var resources = await PrepareSessionResourcesAsync();
        _host.Store.SetSetting("proactive:v1", "invalid private state");
        try
        {
            var result = Assert.Single(await _host.DeleteSessionsAsync("default", [resources.Snapshot], Token));
            Assert.True(result.Deleted);
            Assert.True(result.CleanupIncomplete);
            Assert.Contains("cleanup", result.Message);
            Assert.DoesNotContain("private", result.Message);
            CheckSessionRemoval(resources);
        }
        finally { _host.Store.SetSetting("proactive:v1", null); }
    }

    [Fact]
    public async Task SessionDirectoryInvalidInventoryPreventsDeleteAndDoesNotBlockLaterRows()
    {
        var broken = _host.CreateChat("default");
        _host.Store.SetSetting("delivery:" + broken.Id, "invalid private inventory");
        var next = _host.CreateChat("default");
        var results = await _host.DeleteSessionsAsync("default", [Session(broken), Session(next)], Token);
        Assert.Equal(SessionDeleteStatus.Failed, results[0].Status);
        Assert.DoesNotContain("private", results[0].Message);
        Assert.Equal(broken, _host.Chat(broken.Id));
        Assert.Equal("invalid private inventory", _host.Store.Setting("delivery:" + broken.Id));
        Assert.True(results[1].Deleted);
        Assert.Null(_host.Store.GetChat(next.Id));
    }

    [Fact]
    public async Task SessionDirectorySingleDeleteKeepsItsOriginalPreCommitCleanupBehavior()
    {
        var resources = await PrepareSessionResourcesAsync();
        _host.Store.SetSetting("proactive:v1", "invalid private state");
        try
        {
            await Assert.ThrowsAsync<System.Text.Json.JsonException>(() =>
                _host.DeleteConversationAsync(resources.Snapshot.Chat.Id));
            Assert.NotNull(_host.Store.GetChat(resources.Snapshot.Chat.Id));
            Assert.True(File.Exists(resources.CopyPath));
            Assert.True(File.Exists(resources.AdvisorPath));
        }
        finally { _host.Store.SetSetting("proactive:v1", null); }
        await _host.DeleteConversationAsync(resources.Snapshot.Chat.Id);
        CheckSessionRemoval(resources);
    }
}
