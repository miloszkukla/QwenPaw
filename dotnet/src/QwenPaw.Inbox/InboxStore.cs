using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QwenPaw.Storage;

namespace QwenPaw.Inbox;

/// <summary>Profile inbox and background work journal. All multi-row transitions are transactional.</summary>
public sealed partial class InboxStore : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    internal TimeProvider Clock { get; }
    internal string Root { get; }
    private bool _disposed;

    public InboxStore(string profileRoot, TimeProvider? clock = null)
    {
        Root = Path.GetFullPath(profileRoot);
        Clock = clock ?? TimeProvider.System;
        _connection = PawStore.OpenProfileDatabase(profileRoot, "inbox.db");
        try
        {
            Write(db =>
            {
                const long applicationId = 0x5150494E; // QPIN
                var version = (long)db.Scalar("PRAGMA user_version")!;
                var id = (long)db.Scalar("PRAGMA application_id")!;
                if (version == 0 && id == 0 && db.Scalar("SELECT 1 FROM sqlite_schema LIMIT 1") is null)
                {
                    db.Execute(Schema);
                    db.Execute($"PRAGMA application_id = {applicationId}");
                }
                else if (version == 1 && id == 0 && MatchesInitialSchema(db))
                    db.Execute($"PRAGMA application_id = {applicationId}");
                else if (version != 1 || id != applicationId)
                    throw new InvalidDataException("This inbox schema is unsupported.");
                return true;
            });
            new Database(_connection).Execute("PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL");
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    // Early native profiles used the same schema with no application ID. Accept
    // them only if every table and index matches a freshly initialized journal.
    private static bool MatchesInitialSchema(Database db)
    {
        static IEnumerable<string> Definitions(Database source) =>
            source.Query("SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL ORDER BY type, name",
                row => row.GetString(0));

        using var connection = Database.Open(":memory:", SqliteOpenMode.Memory);
        var reference = new Database(connection);
        reference.Execute(Schema);
        return Definitions(db).SequenceEqual(Definitions(reference));
    }

    private const string Schema = """
        CREATE TABLE inbox (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            data TEXT NOT NULL CHECK(json_valid(data)),
            id TEXT AS (json_extract(data,'$.Id')) NOT NULL UNIQUE,
            agent TEXT AS (json_extract(data,'$.AgentId')) NOT NULL,
            run_id TEXT AS (json_extract(data,'$.RunId')),
            decision_id TEXT AS (json_extract(data,'$.Decision.Id')),
            decision_state TEXT AS (json_extract(data,'$.Decision.State')),
            source TEXT AS (json_extract(data,'$.SourceType')) NOT NULL,
            status TEXT AS (json_extract(data,'$.Status')) NOT NULL,
            seen INTEGER AS (json_extract(data,'$.Read')) NOT NULL,
            UNIQUE(agent, decision_id)
        ) STRICT;
        CREATE INDEX inbox_agent ON inbox(agent, seq DESC);
        CREATE INDEX inbox_trace ON inbox(agent, run_id);
        CREATE TABLE notifications (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            agent TEXT NOT NULL,
            created INTEGER NOT NULL,
            data TEXT NOT NULL CHECK(json_valid(data))
        ) STRICT;
        CREATE TABLE traces (
            agent TEXT NOT NULL,
            run_id TEXT NOT NULL,
            data TEXT NOT NULL CHECK(json_valid(data)),
            PRIMARY KEY(agent, run_id)
        ) STRICT;
        CREATE TABLE tasks (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            worker TEXT,
            data TEXT NOT NULL CHECK(json_valid(data)),
            id TEXT AS (json_extract(data,'$.TaskId')) NOT NULL UNIQUE,
            agent TEXT AS (json_extract(data,'$.CallerAgentId')) NOT NULL,
            session TEXT AS (json_extract(data,'$.CallerSessionId')) NOT NULL,
            client_id TEXT AS (json_extract(data,'$.ClientRequestId')),
            parent TEXT AS (json_extract(data,'$.ParentTaskId')),
            root TEXT AS (json_extract(data,'$.RootTaskId')) NOT NULL,
            state TEXT AS (json_extract(data,'$.State')) NOT NULL,
            UNIQUE(agent, session, client_id)
        ) STRICT;
        CREATE INDEX task_list ON tasks(agent, session, seq DESC);
        CREATE INDEX task_running ON tasks(state);
        CREATE INDEX task_parent ON tasks(parent);
        CREATE TABLE artifacts (
            task_id TEXT PRIMARY KEY REFERENCES tasks(id) ON DELETE CASCADE,
            content BLOB NOT NULL
        ) STRICT;
        PRAGMA user_version = 1;
        """;

    private T Read<T>(Func<Database, T> action) => Transact(action, deferred: true);
    private T Write<T>(Func<Database, T> action) => Transact(action, deferred: false);

    private T Transact<T>(Func<Database, T> action, bool deferred)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred);
            var result = action(new Database(_connection, transaction));
            transaction.Commit();
            return result;
        }
    }

    private static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    private static T Decode<T>(string value) =>
        JsonSerializer.Deserialize<T>(value, Json) ?? throw new InvalidDataException("Invalid inbox record.");

    private static string Clip(string text, int limit) =>
        text.Length <= limit ? text : string.Concat(text.EnumerateRunes().Take(limit));

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _connection.Dispose();
            if (_lease is not null)
            {
                _lease.Dispose();
                File.Delete(_lease.Name);
            }
        }
    }
}
