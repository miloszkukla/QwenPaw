using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Inbox.Tests;

public sealed class InboxTests : IDisposable
{
    private readonly string _profile = Directory.CreateTempSubdirectory("paw-inbox-").FullName;

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static InboxMessage Message(string agent = "alice", string body = "News", string source = "cron",
        string? runId = null) => new(agent, source, "job", "finished", "success", "Update", body, RunId: runId);

    [Fact]
    public void InboxFilteringCountsBeforePagingAndNotificationsAreRepeatable()
    {
        var clock = new Clock();
        using var inbox = new InboxStore(_profile, clock);
        var first = inbox.Publish(Message());
        inbox.Publish(Message("bob"));
        var latest = inbox.Publish(Message(body: new string('猫', 800), source: "mail"));
        inbox.Publish(Message(body: "HEARTBEAT_OK", source: "heartbeat"));
        var page = inbox.Query("alice", limit: 1, offset: 1);
        Assert.Equal(3, page.Total);
        Assert.Equal(3, page.UnreadCount);
        Assert.Equal(latest.Id, Assert.Single(page.Events).Id);
        Assert.Equal(0, inbox.MarkRead("bob", [first.Id]));
        Assert.Equal(1, inbox.MarkRead("alice", [first.Id, first.Id]));
        Assert.Equal(0, inbox.MarkRead("alice", [first.Id]));
        Assert.Equal(1, inbox.MarkAllRead("alice", ["mail"]));
        Assert.Equal(1, inbox.Query("alice", unreadOnly: true).Total);
        Assert.Equal(3, inbox.Query("alice").Total);
        Assert.Equal(2, inbox.Query("alice", sourceTypes: ["cron", "mail"]).Total);
        var notifications = inbox.Notifications("alice");
        Assert.Equal(2, notifications.Count);
        Assert.Equal(500, notifications[^1].Body.Length);
        Assert.Equal(notifications, inbox.Notifications("alice"));
        clock.Now = clock.Now.AddMinutes(6);
        Assert.Empty(inbox.Notifications("alice"));
        Assert.Equal(3, inbox.Query("alice").Total);
    }

    [Fact]
    public void PendingRequestsResolveOnceAndExpiredActionsCannotBeApproved()
    {
        var clock = new Clock();
        using var inbox = new InboxStore(_profile, clock);
        var decision = new Decision("permission", ExpiresAt: clock.Now.AddSeconds(5));
        var request = Message(source: "approval") with { Decision = decision };
        var first = inbox.Publish(request);
        Assert.Equal(first.Id, inbox.Publish(request).Id);
        Assert.Throws<InvalidOperationException>(() => inbox.Delete("alice", first.Id));
        Assert.False(inbox.ResolveDecision("bob", decision.Id, DecisionState.Approved));
        Assert.True(inbox.ResolveDecision("alice", decision.Id, DecisionState.Denied));
        Assert.False(inbox.ResolveDecision("alice", decision.Id, DecisionState.Approved));
        Assert.Empty(inbox.Pending("alice"));
        Assert.Equal(0, inbox.Query("alice").UnreadCount);
        var next = inbox.Publish(request with { Decision = decision with { Id = "expire" } });
        clock.Now = clock.Now.AddSeconds(6);
        Assert.False(inbox.ResolveDecision("alice", "expire", DecisionState.Approved));
        var expired = Assert.Single(inbox.Query("alice", eventId: next.Id).Events);
        Assert.Equal(DecisionState.Expired, expired.Decision!.State);
        Assert.True(expired.Read);
        Assert.Empty(inbox.Notifications("alice"));
    }

    [Fact]
    public void AclSenderMatchingRequiresAgentPendingStatusAndAddress()
    {
        using var inbox = new InboxStore(_profile);
        var sender = Message(source: "mail") with
        {
            Payload = JsonSerializer.SerializeToElement(new { acl_status = "pending", acl_sender_address = " Ada@Example.Org " })
        };
        inbox.Publish(sender);
        inbox.Publish(sender with { AgentId = "bob" });
        inbox.Publish(Message());
        Assert.Equal(1, inbox.Query("alice", excludeAclPending: true).Total);
        Assert.Equal(0, inbox.MarkSenderRead("alice", "other@example.org"));
        Assert.Equal(1, inbox.MarkSenderRead("alice", "ada@example.org"));
        Assert.Equal(1, inbox.Query("bob").UnreadCount);
        Assert.Equal(1, inbox.Query("alice").UnreadCount);
    }

    [Fact]
    public void TraceSnapshotsCollapseByIdAndAreRetainedUntilTheLastScopedReferenceIsDeleted()
    {
        const string run = "run-one";
        using var inbox = new InboxStore(_profile);
        var first = inbox.Publish(Message(runId: run));
        var other = inbox.Publish(Message(runId: run));
        inbox.SaveTrace("bob", run, [new ChatMessage(Role.User, "Bob")]);
        var assistant = new ChatMessage(Role.Assistant, "draft");
        inbox.SaveTrace("alice", run, [new ChatMessage(Role.User, "⟦literal⟧"), assistant]);
        var final = assistant with { Text = "answer\n⟦headline⟧", Reasoning = "private" };
        inbox.SaveTrace("alice", run, [new ChatMessage(Role.Assistant, "stream", IsPartial: true), final], "completed");
        var trace = inbox.GetTrace("alice", run)!;
        Assert.Equal(2, trace.Events.Count);
        Assert.Equal("⟦literal⟧", trace.Events[0].Event.Text);
        Assert.Equal("answer", trace.Events[1].Event.Text);
        Assert.Null(trace.Events[1].Event.Reasoning);
        Assert.False(inbox.Delete("bob", first.Id).Deleted);
        Assert.False(inbox.Delete("alice", first.Id).TraceDeleted);
        Assert.NotNull(inbox.GetTrace("alice", run));
        Assert.True(inbox.Delete("alice", other.Id).TraceDeleted);
        Assert.Null(inbox.GetTrace("alice", run));
        Assert.NotNull(inbox.GetTrace("bob", run));
    }

    [Fact]
    public void RefusesAnUnrelatedDatabaseWithoutChangingItsSchemaOrData()
    {
        var path = Path.Combine(_profile, "inbox.db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE unrelated(note TEXT); INSERT INTO unrelated VALUES('leave alone')";
            command.ExecuteNonQuery();
        }
        var original = File.ReadAllBytes(path);
        Assert.Throws<InvalidDataException>(() => new InboxStore(_profile));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    [Fact]
    public void PreservesRecordsFromAnEarlyNativeJournalWithoutAnApplicationId()
    {
        string id;
        using (var original = new InboxStore(_profile))
            id = original.Publish(Message()).Id;

        var path = Path.Combine(_profile, "inbox.db");
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA application_id = 0";
            command.ExecuteNonQuery();
        }
        using var reopened = new InboxStore(_profile);
        Assert.Equal(id, Assert.Single(reopened.Query("alice").Events).Id);
    }

    public void Dispose() => Directory.Delete(_profile, recursive: true);
}
