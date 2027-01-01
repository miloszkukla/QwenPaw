using System.Security.Cryptography;
using QwenPaw.Storage;

namespace QwenPaw.Portability.Tests;

public sealed partial class UpstreamHistoryPathTests
{
    [Theory]
    [InlineData("state/legacy.db")]
    [InlineData("state/legacy.sqlite")]
    [InlineData("state/legacy.sqlite3")]
    public void CommittedWalRowsAreReviewedAndAWalOnlyChangeInvalidatesApproval(string relative)
    {
        Agent(relative.Replace('/', '\\'));
        string filename = Path.Combine(Source, relative);
        using var writer = Open(filename);
        Execute(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
        Execute(writer, Schema);
        Add(writer, "in main");
        Execute(writer, "PRAGMA wal_checkpoint(TRUNCATE);");
        Add(writer, "in WAL");
        Assert.True(new FileInfo(filename + "-wal").Length > 0);
        var original = Stamp();
        var databaseHash = SHA256.HashData(File.ReadAllBytes(filename));

        var plan = Preview();
        var owner = Assert.Single(plan.Agents);
        Assert.Equal(2, owner.Messages);
        Assert.Contains(relative, owner.Files);
        Assert.Contains(relative + "-wal", owner.Files);
        Assert.DoesNotContain(relative + "-shm", owner.Files);
        Assert.DoesNotContain(relative + "-journal", owner.Files);
        Assert.Equal(original, Stamp());

        Add(writer, "after preview");
        Assert.Equal(databaseHash, SHA256.HashData(File.ReadAllBytes(filename)));
        var changed = Stamp();
        Assert.Throws<InvalidDataException>(() => Apply(plan));
        NoPublication();
        Assert.Equal(changed, Stamp());
        var next = Preview();
        Assert.NotEqual(plan.Fingerprint, next.Fingerprint);
        Assert.Equal(3, Apply(next).Messages);
        Assert.Equal(changed, Stamp());
        using var store = new PawStore(Target);
        Assert.Equal(["in main", "in WAL", "after preview"], Messages(store));
    }

    [Fact]
    public void ADetachedWalCanBeReadWithoutCreatingTheMissingIndexOnTheSource()
    {
        Agent(@"state\events.sqlite");
        var live = Path.Combine(_root.FullName, "fixture", "live.db");
        var selected = Path.Combine(Source, "state", "events.sqlite");
        Directory.CreateDirectory(Path.GetDirectoryName(selected)!);
        using (var writer = Open(live))
        {
            Execute(writer, "PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;");
            Execute(writer, Schema);
            Add(writer, "detached");
            File.Copy(live, selected);
            File.Copy(live + "-wal", selected + "-wal");
        }
        var original = Stamp();
        var plan = Preview();
        Assert.Equal(1, Apply(plan).Messages);
        using var store = new PawStore(Target);
        Assert.Equal(["detached"], Messages(store));
        Assert.False(File.Exists(selected + "-shm"));
        Assert.Equal(original, Stamp());
    }

    [Fact]
    public void AnUncheckpointedWalAppearingAfterAPreviewRequiresANewDecision()
    {
        Agent("state/events.sqlite3");
        var path = Database("state/events.sqlite3", "first");
        using (var db = Open(path)) Execute(db, "PRAGMA journal_mode=WAL;");
        Assert.False(File.Exists(path + "-wal"));
        var plan = Preview();
        using var writer = Open(path);
        Add(writer, "new row");
        Assert.True(File.Exists(path + "-wal"));
        Assert.Throws<InvalidDataException>(() => Apply(plan));
        NoPublication();
        var next = Preview();
        Assert.Contains("state/events.sqlite3-wal", next.Agents[0].Files);
        Assert.Equal(2, Apply(next).Messages);
    }

    [Fact]
    public void ByteChangesWithTheSameSizeAndTimestampStillInvalidateTheReview()
    {
        Agent("state/events.db");
        var path = Database("state/events.db", "first");
        var original = File.GetLastWriteTimeUtc(path);
        long length = new FileInfo(path).Length;
        var review = Preview();
        using (var db = Open(path))
            Execute(db, "UPDATE conversation_history SET content = 'later'");
        File.SetLastWriteTimeUtc(path, original);
        Assert.Equal(length, new FileInfo(path).Length);
        Assert.NotEqual(review.Fingerprint, Preview().Fingerprint);
        Assert.Throws<InvalidDataException>(() => Apply(review));
        NoPublication();
    }

    [Fact]
    public void CurrentTranscriptsOverrideLegacyRowsAndOtherLegacySessionsStillImport()
    {
        Agent("scroll/events.sqlite3");
        Put("chats.json", """
            {"chats":[{"id":"current","session_id":"shared","user_id":"user","storage_id":"owner"}]}
            """);
        var legacy = Database("scroll/events.sqlite3", "outdated");
        using (var db = Open(legacy)) Add(db, "another session", session: "unregistered");
        using (var db = Open(Path.Combine(Source, "transcripts/owner.db")))
            Execute(db, """
                PRAGMA application_id=0x51504345;
                PRAGMA user_version=1;
                CREATE TABLE transcript_sessions(session_id TEXT, user_id TEXT, channel TEXT, storage_id TEXT);
                INSERT INTO transcript_sessions VALUES ('shared','user','console','owner');
                CREATE TABLE transcript_turns(session_id TEXT, turn_id TEXT, turn_seq INTEGER, status TEXT, created_at TEXT, finished_at TEXT);
                INSERT INTO transcript_turns VALUES ('shared','round',1,'completed','2022-10-12T10:00:00Z','2022-10-12T10:00:30Z');
                CREATE TABLE projection_turn_usage(session_id TEXT, turn_id TEXT, usage_json TEXT);
                CREATE TABLE transcript_messages(session_id TEXT, turn_id TEXT, message_id TEXT, ordinal INTEGER, role TEXT,
                    payload_json TEXT, created_at TEXT DEFAULT '2022-10-12T10:00:00Z', superseded_at TEXT);
                CREATE VIEW transcript_message_payloads AS SELECT * FROM transcript_messages;
                INSERT INTO transcript_messages(session_id,turn_id,message_id,ordinal,role,payload_json) VALUES
                    ('shared','round','a',1,'user','{"type":"message","content":[{"type":"text","text":"current"}]}');
                """);
        var original = Stamp();
        var plan = Preview();
        Assert.Equal(2, Assert.Single(plan.Agents).Messages);
        Assert.Contains("transcripts/", plan.Agents[0].Files);
        Assert.Contains("scroll/events.sqlite3", plan.Agents[0].Files);
        Assert.Equal(2, Apply(plan).Chats);
        Assert.Equal(original, Stamp());
        using var store = new PawStore(Target);
        Assert.Equal("current", Assert.Single(store.History("current")).Text);
        var extra = Assert.Single(store.Chats("writer"), chat => chat.SessionId == "unregistered");
        Assert.Equal("another session", Assert.Single(store.History(extra.Id)).Text);
        Assert.DoesNotContain("outdated", Messages(store));
    }

    [Fact]
    public void ASharedLegacySessionCannotBeAssignedToTwoTranscriptOwners()
    {
        Agent("state/events.db");
        Database("state/events.db", "ambiguous");
        Put("chats.json", """
            {"chats":[{"id":"a","session_id":"shared","user_id":"one"},{"id":"b","session_id":"shared","user_id":"two"}]}
            """);
        var before = Stamp();
        Assert.Throws<InvalidDataException>(Preview);
        Assert.Equal(before, Stamp());
        NoPublication();
    }

    [Fact]
    public void PendingRollbackRecoveryAndOrphanedSidecarsAreNeverOpenedAsHistory()
    {
        Agent("state/events.db");
        var path = Database("state/events.db", "data");
        Put("state/events.db-journal", "pending");
        var original = Stamp();
        Assert.Throws<InvalidOperationException>(Preview);
        Assert.Equal(original, Stamp());
        File.Delete(path + "-journal");
        File.Delete(path);
        Put("state/events.db-wal", "orphan");
        original = Stamp();
        Assert.Throws<InvalidDataException>(Preview);
        Assert.Equal(original, Stamp());
        NoPublication();
    }
}
