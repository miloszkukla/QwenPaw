using System.Text.Json;
using Microsoft.Data.Sqlite;
using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Scheduling;
using QwenPaw.Storage;
using QwenPaw.Workspace;

namespace QwenPaw.Portability;

internal sealed record NativeState(string[] Agents, int Chats, int Jobs, ApplicationInventory Inventory)
{
    internal static void Snapshot(string source, string destination)
    {
        // POSIX record locks can be released by closing a second raw handle to
        // the same database. Let SQLite coordinate with any open native host.
        Transfer.RequireRegular(source);
        var wal = File.Exists(source + "-wal");
        var shm = File.Exists(source + "-shm");
        if (wal) Transfer.RequireRegular(source + "-wal");
        if (shm) Transfer.RequireRegular(source + "-shm");
        if (wal && !shm)
            throw new InvalidOperationException("Reopen the native profile for database recovery before exporting.");
        // A closed WAL database can otherwise acquire new, empty sidecars on
        // read-only open. The source inventory is checked again after capture.
        var location = wal ? source : new Uri(Path.GetFullPath(source)).AbsoluteUri + "?immutable=1";
        using var input = Open(location, SqliteOpenMode.ReadOnly);
        using (Transfer.Create(destination)) { }
        using var output = Open(destination, SqliteOpenMode.ReadWrite);
        input.BackupDatabase(output);
    }

    internal static NativeState Validate(Stage stage, bool restrict, CancellationToken token,
        HashSet<string>? selected = null, List<string>? excluded = null)
    {
        token.ThrowIfCancellationRequested();
        var primary = Path.Combine(stage.Content, "qwenpaw.db");
        var inbox = Path.Combine(stage.Content, "inbox.db");
        if (!File.Exists(primary))
            throw new InvalidDataException("A native profile needs qwenpaw.db.");
        var reference = Path.Combine(stage.Scratch, "reference");
        using var store = new PawStore(reference);
        using var journal = new InboxStore(reference);
        var keys = Normalize(primary, Path.Combine(reference, "qwenpaw.db"), isInbox: false);
        if (File.Exists(inbox))
            Normalize(inbox, Path.Combine(reference, "inbox.db"), isInbox: true);

        // Copy typed records into the trusted schema. Never install SQL from a submitted archive.
        store.Restore(primary);
        var agents = store.Agents();
        if (selected != null)
        {
            if (!selected.IsSubsetOf(agents.Select(a => a.Id)))
                throw new KeyNotFoundException("Selected agent does not exist in this profile.");
            foreach (var removed in agents.Where(agent => !selected.Contains(agent.Id)))
                store.DeleteAgent(removed.Id);
            agents = store.Agents();
        }
        var inventory = new ApplicationInventory();
        var providers = new HashSet<string>(StringComparer.Ordinal);
        var ids = agents.Select(agent => agent.Id).ToArray();
        if (ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Length)
            throw new InvalidDataException("Agent names conflict on a case-insensitive system.");
        var chats = 0;
        if (restrict) store.SaveProvider(Transfer.Local);
        foreach (var agent in agents)
        {
            token.ThrowIfCancellationRequested();
            var history = store.Chats(agent.Id, true);
            chats += history.Count;
            inventory.ValidateFiles(stage, agent.Id, token);
            PersonaTransfer.Apply(store, stage.Content, agent.Id, restrict);
            providers.Add(agent.ProviderId);
            if (agent.FallbackProviderId != null) providers.Add(agent.FallbackProviderId);
            foreach (var chat in history)
            {
                ChatReasoning.Validate(chat);
                if (chat.ProviderId != null) providers.Add(chat.ProviderId);
            }
            if (restrict)
            {
                store.SaveAgent(agent with
                {
                    ProviderId = Transfer.Local.Id,
                    FallbackProviderId = null,
                    ToolsEnabled = false,
                    ShellEnabled = false
                });
                foreach (var chat in history.Where(c => c.ProviderId is not null))
                    store.SaveChat(chat with { ProviderId = null });
            }
            var root = Transfer.Workspace(stage.Content, agent.Id);
            if (!Directory.Exists(root)) continue;
            var files = new WorkspaceService(root);
            var skills = files.ListSkills();
            if (restrict)
            {
                foreach (var skill in skills.Where(s => s.Enabled))
                    files.SetSkillEnabled(skill.Name, false);
                var projects = Path.Combine(root, ".qwenpaw", "projects.json");
                if (File.Exists(projects)) File.Delete(projects);
            }
        }
        inventory.ValidateSettings(store, keys, ids, restrict, selected != null, excluded, token);
        foreach (var provider in store.Providers())
        {
            if (restrict && provider.Id != Transfer.Local.Id || selected != null && !providers.Contains(provider.Id))
                store.DeleteProvider(provider.Id);
            else CheckProvider(provider);
        }
        var jobs = ValidateJobs(stage.Content, ids, restrict, selected != null);
        var clean = Path.Combine(stage.Scratch, "conversations.db");
        store.Backup(clean);
        // Rebuild free pages after excluding private settings or other agents from this copy.
        using (var compact = Open(clean, SqliteOpenMode.ReadWrite))
        using (var command = compact.CreateCommand())
        {
            command.CommandText = "VACUUM";
            command.ExecuteNonQuery();
        }
        File.Move(clean, primary, overwrite: true);
        return new NativeState(ids, chats, jobs, inventory);
    }

    private static void CheckProvider(ProviderProfile provider)
    {
        if (provider.KeyVariable is { Length: > 0 } key &&
            (key.Length > 256 || ConnectorEnvironment.IsReserved(key) || key.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '_')))
            throw new InvalidDataException("Store provider credentials in environment variables.");
        if (Uri.TryCreate(provider.BaseUrl, UriKind.Absolute, out var address) &&
            (address.UserInfo.Length > 0 || address.Query.Length > 0 || address.Fragment.Length > 0))
            throw new InvalidDataException("Remove embedded credentials and query parameters from provider endpoints.");
    }

    private static int ValidateJobs(string root, string[] agents, bool restrict, bool subset)
    {
        var path = Path.Combine(root, "jobs.json");
        if (!File.Exists(path)) return 0;
        if (new FileInfo(path).Length > Transfer.MaxManifest)
            throw new InvalidDataException("Scheduler state exceeds the size limit.");
        using (var document = JsonDocument.Parse(File.ReadAllBytes(path),
                   new JsonDocumentOptions { AllowDuplicateProperties = false }))
        {
            if (!document.RootElement.TryGetProperty("Jobs", out var entries) ||
                entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() > 10000)
                throw new InvalidDataException("Invalid scheduler state.");
            if (entries.EnumerateArray().Any(item => item.TryGetProperty("Running", out var running) &&
                running.ValueKind != JsonValueKind.Null))
                throw new InvalidOperationException("Stop running jobs before transferring the profile.");
        }
        using var scheduler = new JobScheduler(path, (_, _) =>
            throw new InvalidOperationException("Schedules cannot execute during a transfer."));
        var list = scheduler.ListJobs();
        foreach (var info in list)
        {
            using var payload = JsonDocument.Parse(info.Job.Payload);
            var job = payload.RootElement;
            if (subset && job.TryGetProperty("AgentId", out var owner) && !agents.Contains(owner.GetString()))
            {
                scheduler.Delete(info.Job.Id);
                continue;
            }
            if (!job.TryGetProperty("AgentId", out var id) || !agents.Contains(id.GetString()) ||
                !job.TryGetProperty("Prompt", out var prompt) || string.IsNullOrWhiteSpace(prompt.GetString()))
                throw new InvalidDataException("A scheduled job is missing its agent or prompt.");
            if (restrict && info.Job.Enabled) scheduler.Pause(info.Job.Id);
        }
        return scheduler.ListJobs().Count;
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            ForeignKeys = true
        }.ToString());
        try
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA trusted_schema = OFF;";
            command.ExecuteNonQuery();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static string[] Values(SqliteConnection source, string sql)
    {
        using var command = source.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0).ReplaceLineEndings("\n"));
        return values.ToArray();
    }

    private static string[] Normalize(string path, string reference, bool isInbox)
    {
        using var trusted = Open(reference, SqliteOpenMode.ReadOnly);
        using var input = Open(path, SqliteOpenMode.ReadWrite);
        const string schema = """
            SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%'
            ORDER BY type, name
            """;
        if (!Values(trusted, schema).SequenceEqual(Values(input, schema)) ||
            !Values(trusted, "PRAGMA user_version").SequenceEqual(Values(input, "PRAGMA user_version")) ||
            !Values(trusted, "PRAGMA application_id").SequenceEqual(Values(input, "PRAGMA application_id")) ||
            Values(input, "PRAGMA integrity_check") is not ["ok"] || Values(input, "PRAGMA foreign_key_check").Length != 0)
            throw new InvalidDataException("The profile database failed validation.");

        var running = isInbox ? "SELECT id FROM tasks WHERE state = 'Running' LIMIT 1"
            : "SELECT id FROM runs WHERE state IN ('Running', 'WaitingForApproval') LIMIT 1";
        if (Values(input, running).Length != 0)
            throw new InvalidOperationException("Stop or recover active work before exporting or restoring.");
        using var normalize = input.CreateCommand();
        normalize.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA journal_mode = DELETE;";
        normalize.ExecuteNonQuery();
        if (isInbox)
        {
            // Remove deleted content from free pages. The original source is never modified.
            normalize.CommandText = "VACUUM";
            normalize.ExecuteNonQuery();
            return [];
        }
        return Values(input, "SELECT key FROM settings");
    }
}
