using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;

namespace QwenPaw.Storage;

/// <summary>One local profile. Every write takes a SQLite write transaction before reading state.</summary>
public sealed partial class PawStore : IPawStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private readonly Lock _gate = new();
    private readonly SqliteConnection _connection;
    private bool _disposed;

    public PawStore(string profileRoot)
    {
        _connection = OpenProfileDatabase(profileRoot, "qwenpaw.db");
        try
        {
            _connection.CreateFunction("contains_text", (string? text, string term) =>
                text?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false, isDeterministic: true);
            Write(Schema.Initialize);
            new Database(_connection).Execute("PRAGMA journal_mode = WAL; PRAGMA synchronous = FULL");
        }
        catch
        {
            _connection.Dispose();
            throw;
        }
    }

    internal static SqliteConnection OpenProfileDatabase(string profileRoot, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profileRoot);
        var directory = Path.GetFullPath(profileRoot);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(directory);
        else
            Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var path = Path.Combine(directory, fileName);
        RejectDatabaseLinks(path);
        if (!File.Exists(path))
        {
            try { CreatePrivateFile(path); }
            catch (IOException) when (File.Exists(path)) { RejectDatabaseLinks(path); }
        }
        return Database.Open(path, SqliteOpenMode.ReadWrite);
    }

    private static void CreatePrivateFile(string path)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var file = new FileStream(path, options);
    }

    private static void RejectDatabaseLinks(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm", "-journal" })
            RejectLink(path + suffix);
    }

    private static void RejectLink(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null || file.Exists && file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("A database or import path resolves through a symbolic link.");
    }

    private T Read<T>(Func<Database, T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return action(new Database(_connection));
        }
    }

    private void Write(Action<Database> action) => Write(db =>
    {
        action(db);
        return true;
    });

    private T Write<T>(Func<Database, T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var transaction = _connection.BeginTransaction(deferred: false);
            try
            {
                var result = action(new Database(_connection, transaction));
                transaction.Commit();
                return result;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                throw new InvalidOperationException("The record conflicts with an existing identity or a required reference.", ex);
            }
        }
    }

    private static T Decode<T>(string value) =>
        JsonSerializer.Deserialize<T>(value, Json) ?? throw new InvalidDataException("A stored record is empty.");

    private static T[] List<T>(Database db, string sql, params object?[] values) =>
        db.Query(sql, row => Decode<T>(row.GetString(0)), values).ToArray();

    private static T? ById<T>(Database db, string table, string id) where T : class =>
        db.Scalar($"SELECT payload FROM {table} WHERE id = $1", id) is string value ? Decode<T>(value) : null;

    private static void Save<T>(Database db, string table, string id, T record)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        db.Execute($"""
            INSERT INTO {table}(id, payload) VALUES ($1, $2)
            ON CONFLICT(id) DO UPDATE SET payload = excluded.payload
            """, id, JsonSerializer.Serialize(record, Json));
    }

    public IReadOnlyList<ProviderProfile> Providers() => Read(db =>
        List<ProviderProfile>(db, "SELECT payload FROM providers ORDER BY rowid"));

    public void SaveProvider(ProviderProfile provider) =>
        Write(db => Save(db, "providers", provider.Id, provider));

    public void DeleteProvider(string id) => Write(db =>
    {
        if (db.Scalar("""
            SELECT 1 FROM agents WHERE provider_id = $1 OR fallback_id = $1
            UNION ALL SELECT 1 FROM chats WHERE provider_id = $1 LIMIT 1
            """, id) is not null)
            throw new InvalidOperationException("Assign a different provider to dependent agents and chats first.");
        db.Execute("""
            DELETE FROM settings WHERE key IN (SELECT 'login:' || id || ':provider:' || $1 FROM agents)
            """, id);
        db.Execute("DELETE FROM providers WHERE id = $1", id);
    });

    public IReadOnlyList<AgentProfile> Agents() => Read(db =>
        List<AgentProfile>(db, "SELECT payload FROM agents ORDER BY rowid"));

    public AgentProfile? GetAgent(string id) => Read(db => ById<AgentProfile>(db, "agents", id));

    public void SaveAgent(AgentProfile agent) =>
        Write(db => Save(db, "agents", agent.Id, agent));

    public AgentProfile UpdateDisabledTools(AgentProfile expected, string[] disabledTools) => Write(db =>
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(disabledTools);
        var current = ById<AgentProfile>(db, "agents", expected.Id)
            ?? throw new InvalidOperationException("The selected agent no longer exists.");
        if (!(current.DisabledTools ?? []).SequenceEqual(expected.DisabledTools ?? [], StringComparer.Ordinal))
            throw new InvalidOperationException("The agent’s tool settings changed. Refresh and review the current list.");
        var updated = current with { DisabledTools = disabledTools.ToArray() };
        Save(db, "agents", current.Id, updated);
        return updated;
    });

    public void CreateAgent(AgentProfile agent) => Write(db =>
    {
        if (db.Scalar("SELECT 1 FROM agents WHERE id = $1 COLLATE NOCASE", agent.Id) is not null)
            throw new InvalidOperationException("This agent ID is already in use.");
        Save(db, "agents", agent.Id, agent);
    });

    public void DeleteAgent(string id) => Write(db =>
    {
        if (db.Scalar("""
            SELECT 1 FROM runs JOIN chats ON chats.id = runs.chat_id
            WHERE chats.agent_id = $1 AND runs.state IN ('Running', 'WaitingForApproval') LIMIT 1
            """, id) is not null)
            throw new InvalidOperationException("Stop this agent's active runs before deleting it.");
        db.Execute("""
            DELETE FROM settings WHERE key = (
                SELECT 'agent-import:drafts:' || value FROM settings WHERE key = 'variable-scope:' || $1
            )
            """, id);
        db.Execute("""
            DELETE FROM settings WHERE key IN (
                SELECT prefix || id FROM chats CROSS JOIN
                    (SELECT 'scroll:' prefix UNION ALL SELECT 'loops:' UNION ALL SELECT 'visual-receipt:'
                     UNION ALL SELECT 'data-chat:' UNION ALL SELECT 'history-dump:' UNION ALL SELECT 'delivery:'
                     UNION ALL SELECT 'modes:' UNION ALL SELECT 'cloud-plan:' UNION ALL SELECT 'cloud-tools:'
                     UNION ALL SELECT 'cloud-session:')
                WHERE agent_id = $1
            ) OR key IN (
                'mail:' || $1, 'team-tools:' || $1, 'scheduling-tools:' || $1, 'document-tools:' || $1,
                'embeddings:' || $1, 'voice:' || $1, 'memory-auto:' || $1, 'memory-error:' || $1,
                'powercontext:' || $1, 'powercontext-error:' || $1, 'tool-offload:' || $1,
                'remote-memory:' || $1, 'remote-memory-error:' || $1, 'memory-revision:' || $1,
                'variable-scope:' || $1, 'acp:' || $1, 'media-tools:' || $1, 'openui:' || $1,
                'web:' || $1, 'mcp:' || $1, 'last-chat:' || $1, 'scroll-options:' || $1, 'loop-options:' || $1,
                'persona:' || $1, 'advisor:' || $1, 'checkpoint-error:' || $1, 'decision-model:' || $1,
                'workflow-modes:' || $1, 'cloud-agents:' || $1, 'auto-title:' || $1
            ) OR (key = 'active-agent' AND value = $1)
              OR (instr(key, 'mobile-receipt:') = 1 AND value IN (SELECT id FROM chats WHERE agent_id = $1))
              OR instr(key, 'creator-chat:' || $1 || ':') = 1
              OR instr(key, 'channel:' || $1 || ':') = 1
              OR instr(key, 'delivery:channel:v1:' || $1 || ':') = 1
              OR instr(key, 'matrix-since:' || $1 || ':') = 1
              OR instr(key, 'login:' || $1 || ':') = 1
            """, id);
        db.Execute("DELETE FROM agents WHERE id = $1", id);
    });

    public string? Setting(string key) =>
        Read(db => (string?)db.Scalar("SELECT value FROM settings WHERE key = $1", key));

    public bool ReplaceSetting(string key, string? expected, string value) =>
        Write(db => ReplaceSetting(db, key, expected, value));

    private static bool ReplaceSetting(Database db, string key, string? expected, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);
        if ((string?)db.Scalar("SELECT value FROM settings WHERE key = $1", key) != expected) return false;
        db.Execute("INSERT OR REPLACE INTO settings(key, value) VALUES ($1, $2)", key, value);
        return true;
    }

    public void SetSetting(string key, string? value) => Write(db =>
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (value is null)
            db.Execute("DELETE FROM settings WHERE key = $1", key);
        else
            db.Execute("""
                INSERT INTO settings(key, value) VALUES ($1, $2)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value
                """, key, value);
    });

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _connection.Dispose();
        }
    }
}
