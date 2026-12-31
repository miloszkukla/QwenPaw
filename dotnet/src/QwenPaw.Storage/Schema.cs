namespace QwenPaw.Storage;

internal static class Schema
{
    private const int ApplicationId = 0x51504E54; // QPNT
    private const int Version = 1;

    internal static void Initialize(Database db)
    {
        if (db.Scalar("PRAGMA application_id") is 0L && db.Scalar("PRAGMA user_version") is 0L &&
            db.Scalar("SELECT 1 FROM sqlite_schema LIMIT 1") is null)
        {
            db.Execute(Definition);
            db.Execute($"PRAGMA application_id = {ApplicationId}; PRAGMA user_version = {Version}");
        }
        CheckVersion(db);
    }

    internal static void CheckVersion(Database db)
    {
        if (!Equals(db.Scalar("PRAGMA application_id"), (long)ApplicationId) ||
            !Equals(db.Scalar("PRAGMA user_version"), (long)Version))
            throw new InvalidDataException("This is not a supported QwenPaw .NET database.");
    }

    // The JSON records are the source of truth. Generated columns keep indexes and
    // ownership constraints in sync without duplicating mutable fields in C#.
    private const string Definition = """
        CREATE TABLE providers (
            id TEXT PRIMARY KEY CHECK(id IS json_extract(payload, '$.Id')),
            payload TEXT NOT NULL CHECK(json_valid(payload))
        ) STRICT;
        CREATE TABLE agents (
            id TEXT PRIMARY KEY CHECK(id IS json_extract(payload, '$.Id')),
            payload TEXT NOT NULL CHECK(json_valid(payload)),
            provider_id TEXT AS (json_extract(payload, '$.ProviderId')) NOT NULL REFERENCES providers(id),
            fallback_id TEXT AS (json_extract(payload, '$.FallbackProviderId')) REFERENCES providers(id)
        ) STRICT;
        CREATE TABLE chats (
            id TEXT PRIMARY KEY CHECK(id IS json_extract(payload, '$.Id')),
            payload TEXT NOT NULL CHECK(json_valid(payload)),
            agent_id TEXT AS (json_extract(payload, '$.AgentId')) NOT NULL REFERENCES agents(id) ON DELETE CASCADE,
            provider_id TEXT AS (json_extract(payload, '$.ProviderId')) REFERENCES providers(id),
            storage_id TEXT AS (json_extract(payload, '$.StorageId')) NOT NULL,
            session_id TEXT AS (json_extract(payload, '$.SessionId')) NOT NULL,
            user_id TEXT AS (coalesce(nullif(json_extract(payload, '$.UserId'), ''), session_id)) NOT NULL,
            channel TEXT AS (json_extract(payload, '$.Channel')) NOT NULL,
            updated TEXT AS (json_extract(payload, '$.UpdatedAt')) NOT NULL,
            pinned INTEGER AS (json_extract(payload, '$.Pinned')) NOT NULL,
            archived INTEGER AS (json_extract(payload, '$.Archived')) NOT NULL,
            UNIQUE(agent_id, storage_id),
            UNIQUE(agent_id, session_id, user_id, channel)
        ) STRICT;
        CREATE INDEX chat_list ON chats(agent_id, pinned DESC, updated DESC, id);
        CREATE TABLE runs (
            id TEXT PRIMARY KEY CHECK(id IS json_extract(payload, '$.Id')),
            payload TEXT NOT NULL CHECK(json_valid(payload)),
            chat_id TEXT AS (json_extract(payload, '$.ChatId')) NOT NULL REFERENCES chats(id) ON DELETE CASCADE,
            started TEXT AS (json_extract(payload, '$.StartedAt')) NOT NULL,
            state TEXT AS (json_extract(payload, '$.State')) NOT NULL
                CHECK(state IN ('Running', 'WaitingForApproval', 'Completed', 'Cancelled', 'Failed', 'Interrupted')),
            UNIQUE(chat_id, id)
        ) STRICT;
        CREATE INDEX run_list ON runs(chat_id, started DESC);
        CREATE UNIQUE INDEX active_run ON runs(chat_id) WHERE state IN ('Running', 'WaitingForApproval');
        CREATE TABLE messages (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            chat_id TEXT NOT NULL REFERENCES chats(id) ON DELETE CASCADE,
            message_id TEXT NOT NULL CHECK(message_id IS json_extract(payload, '$.Id')),
            run_id TEXT,
            payload TEXT NOT NULL CHECK(json_valid(payload)),
            UNIQUE(chat_id, message_id),
            FOREIGN KEY (chat_id, run_id) REFERENCES runs(chat_id, id) ON DELETE CASCADE
        ) STRICT;
        CREATE INDEX chat_history ON messages(chat_id, seq);
        CREATE TABLE settings (key TEXT PRIMARY KEY, value TEXT NOT NULL) STRICT;
        """;
}
