using System.Globalization;
using Microsoft.Data.Sqlite;
using Tomlyn;
using Tomlyn.Model;

namespace QwenPaw.AgentImport;

internal sealed class CodexAutomations(ImportScan scan)
{
    private sealed record Definition(string? Id, string? Name, string? Prompt,
        string? Rule, string? RunAt, string? Zone, double Updated);

    private readonly Dictionary<string, Definition> _definitions = new(StringComparer.Ordinal);
    private readonly HashSet<string> _runs = new(StringComparer.Ordinal);
    private int _remainingRuns = 100_000;
    private int _remainingRows = 10_000;
    private int _remainingText = 24 << 20;

    internal static HashSet<string> Read(ImportScan scan)
    {
        var reader = new CodexAutomations(scan);
        reader.ReadToml();
        foreach (var file in scan.Home.Files("sqlite", ".db"))
        {
            scan.Token.ThrowIfCancellationRequested();
            scan.Home.Database(file.Path, reader.ReadDatabase);
        }
        foreach (var (id, task) in reader._definitions.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            scan.Token.ThrowIfCancellationRequested();
            if (task.Prompt is not { Length: > 0 and <= 20000 } prompt || string.IsNullOrWhiteSpace(prompt) ||
                prompt.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
            {
                scan.Warn("Skipped a Codex automation with a missing, unsafe or oversized prompt.");
                continue;
            }
            string name = CodexReader.Title(task.Name ?? "");
            if (name.Length == 0)
                name = "Codex automation " + ImportScan.Short(id, 8);
            scan.Add(CodexSchedule.Draft(scan, id, name, prompt.Trim(), task.Rule, task.RunAt, task.Zone));
        }
        return reader._runs;
    }

    private void Add(Definition definition)
    {
        if (!CodexReader.ValidId(definition.Id))
        {
            scan.Warn("Skipped a Codex automation with an invalid identifier.");
            return;
        }
        string id = definition.Id!.Trim();
        if (_definitions.TryGetValue(id, out var previous) && previous.Updated >= definition.Updated)
            return;
        int cost = definition.Prompt?.Length ?? 0;
        if (cost > 20_000)
        {
            definition = definition with { Prompt = null };
            cost = 0;
        }
        if (_remainingText < cost)
        {
            scan.Warn("Codex automation text limit reached.");
            return;
        }
        _remainingText -= cost;
        _definitions[id] = definition;
    }

    private void ReadToml()
    {
        var options = new TomlSerializerOptions { MaxDepth = 32 };
        foreach (string dir in scan.Home.Directories("automations"))
        {
            scan.Token.ThrowIfCancellationRequested();
            if (_remainingRows == 0)
            {
                scan.Warn("Codex automation definition limit reached.");
                break;
            }
            if (scan.Home.Text(dir + "/automation.toml") is not { } text)
                continue;
            _remainingRows--;
            try
            {
                if (TomlSerializer.Deserialize<TomlTable>(text, options) is not { } doc)
                    continue;
                static TomlTable? Table(TomlTable table, string key) =>
                    table.TryGetValue(key, out var value) ? value as TomlTable : null;
                var main = Table(doc, "automation") ?? doc;
                var timing = Table(main, "schedule") ?? Table(doc, "schedule") ?? main;
                string? Pick(string[] keys, params TomlTable[] scopes)
                {
                    foreach (var table in scopes)
                        foreach (var key in keys)
                            if (table.TryGetValue(key, out var value))
                                return value switch
                                {
                                    string s => s,
                                    TomlDateTime date when keys[0] == "run_at" => date.ToString(),
                                    DateTime dt when keys[0] == "run_at" => dt.ToString("O", CultureInfo.InvariantCulture),
                                    DateTimeOffset dto when keys[0] == "run_at" => dto.ToString("O", CultureInfo.InvariantCulture),
                                    _ => "\0"
                                };
                    return null;
                }
                // A TOML definition takes precedence over every SQLite projection of this ID.
                Add(new(Pick(["id", "automation_id", "automationId"], main) ?? Path.GetFileName(dir),
                    Pick(["name", "title"], main), Pick(["prompt", "task", "instruction"], main),
                    Pick(["rrule", "rule"], main, timing, doc),
                    Pick(["run_at", "runAt", "scheduled_at", "scheduledAt"], main, timing, doc),
                    Pick(["timezone", "time_zone", "timeZone", "tzid"], main, timing, doc),
                    double.PositiveInfinity));
            }
            catch (Exception ex) when (ex is TomlException or FormatException or ArgumentException or OverflowException)
            {
                scan.Warn("Skipped a malformed Codex automation definition.");
            }
        }
    }

    private void ReadDatabase(SqliteConnection db)
    {
        // Only project run IDs. Archived run bodies and execution settings are never selected.
        var runs = Columns(db, "automation_runs");
        if (runs.Contains("thread_id"))
        {
            using var command = db.CreateCommand();
            command.CommandText = $"SELECT {Column(runs, "thread_id", 2048)} FROM main.automation_runs LIMIT $limit";
            command.Parameters.AddWithValue("$limit", _remainingRuns + 1);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                scan.Token.ThrowIfCancellationRequested();
                if (_remainingRuns == 0)
                {
                    scan.Warn("Codex automation run exclusion limit reached.");
                    break;
                }
                _remainingRuns--;
                if (reader.IsDBNull(0))
                    continue;
                var id = reader.GetString(0);
                if (CodexReader.ValidId(id))
                    _runs.Add(id.Trim());
                else
                    scan.Warn("Ignored an invalid Codex automation run identifier.");
            }
        }

        var fields = Columns(db, "automations");
        if (!fields.Contains("id"))
        {
            if (fields.Count > 0)
                scan.Warn("Skipped a Codex automation table without an identifier.");
            return;
        }
        using var select = db.CreateCommand();
        select.CommandText = $"""
            SELECT {Column(fields, "id", 2048)}, {Column(fields, "name", 800)},
                   {Column(fields, "prompt", 80000)}, {Column(fields, "rrule", 16384)},
                   {Column(fields, "run_at", 1024)}, {Column(fields, "timezone", 400)},
                   {Column(fields, "updated_at", 64, numeric: true)}
            FROM main.automations LIMIT $limit
            """;
        select.Parameters.AddWithValue("$limit", _remainingRows + 1);
        using var rows = select.ExecuteReader();
        while (rows.Read())
        {
            scan.Token.ThrowIfCancellationRequested();
            if (_remainingRows == 0)
            {
                scan.Warn("Codex automation definition limit reached.");
                break;
            }
            _remainingRows--;
            string? Get(int index) => rows.IsDBNull(index) ? null : rows.GetString(index);
            var score = double.TryParse(Get(6), NumberStyles.Float, CultureInfo.InvariantCulture, out var updated)
                && double.IsFinite(updated) ? updated : double.NegativeInfinity;
            Add(new(Get(0), Get(1), Get(2), Get(3), Get(4), Get(5), score));
        }
    }

    private static HashSet<string> Columns(SqliteConnection db, string table)
    {
        using var query = db.CreateCommand();
        query.CommandText = """
            SELECT name FROM pragma_table_xinfo($table, 'main')
            WHERE hidden = 0 AND length(CAST(name AS BLOB)) <= 64
              AND EXISTS (SELECT 1 FROM pragma_table_list WHERE schema = 'main' AND name = $table AND type = 'table')
            LIMIT 128
            """;
        query.Parameters.AddWithValue("$table", table);
        using var reader = query.ExecuteReader();
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (reader.Read())
            columns.Add(reader.GetString(0));
        return columns;
    }

    // Only the fixed literals above may form identifiers. Reject oversized values in SQLite.
    private static string Column(HashSet<string> fields, string name, int bytes, bool numeric = false)
    {
        if (!fields.Contains(name))
            return "NULL";
        var type = numeric ? "('integer','real','text')" : "('text')";
        return $"CASE WHEN {name} IS NULL THEN NULL WHEN typeof({name}) IN {type} " +
            $"AND length(CAST({name} AS BLOB)) <= {bytes} THEN CAST({name} AS TEXT) ELSE char(0) END";
    }
}
