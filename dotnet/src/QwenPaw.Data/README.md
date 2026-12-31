# QwenPaw Data

This .NET 11 module brings the local analysis workflow from the bundled [QwenPaw-Data app](../../../plugins/apps/qwenpaw-data/README.md) to native hosts. A person chooses an agent, imports a snapshot and selects it for a chat. The agent can inspect the schema, run an approved query, cite the resulting evidence and prepare a chart or report.

The local engine uses Microsoft.Data.Sqlite and SQLitePCLRaw. It requires no Python runtime, database server or separate model. The host can use its existing chat provider to turn questions into queries. The module does not start the upstream enterprise services, connect to remote databases, infer a knowledge graph or run the separate DataBridge and Skill-Hub orchestration stack.

## Try a local analysis

Use a CSV named `transactions.csv` with these synthetic rows.

```csv
day,product,value
2026-03-01,X,15
2026-03-01,X,3
2026-03-02,X,10
2026-03-01,Y,6
```

```sh
qwenpaw data csv sales transactions.csv
qwenpaw data show sales
qwenpaw data query sales "SELECT day, SUM(value) AS total FROM records WHERE product = 'X' AND day >= '2026-03-01' AND day < '2026-04-01' GROUP BY day ORDER BY day"
qwenpaw data history sales
```

The expected daily totals for product X are 18 and 10. Assign the returned trace ID to `RESULT` before exporting.

```sh
qwenpaw data result sales "$RESULT"
qwenpaw data export sales "$RESULT" json sales.json
qwenpaw data export sales "$RESULT" markdown report.md
qwenpaw data export sales "$RESULT" csv totals.csv
qwenpaw data export sales "$RESULT" bar totals.svg day total
```

For a standalone SQLite database, inspect table names first and import only the approved tables. A dataset can include multiple related tables from a single source.

```sh
qwenpaw data tables shop.sqlite
qwenpaw data sqlite shop shop.sqlite orders regions
qwenpaw data show shop
qwenpaw data query shop "SELECT r.label, SUM(o.price) AS revenue FROM orders o JOIN regions r ON r.id = o.region GROUP BY r.label ORDER BY revenue DESC"
```

Use `qwenpaw data link CHAT_ID sales` to select a dataset for an active local chat. `qwenpaw data selected CHAT_ID` lists the saved revision grants. `qwenpaw data unlink CHAT_ID` removes the selection. Removing a dataset with `qwenpaw data remove sales --confirm` deletes its private snapshot and saved results. The original source and previously exported files remain in place.

## Host API

```csharp
var data = new DataWorkspace(privateAnalysisRoot, agentId);
var info = await data.ImportCsvAsync("sales", approvedFile,
    "One row per transaction. Values are in USD.", cancellationToken);
var result = await data.QueryAsync(info.Id,
    "SELECT day, SUM(value) AS total FROM records GROUP BY day ORDER BY day",
    maxRows: 100, cancellationToken: cancellationToken);
var chart = await data.ExportAsync(info.Id, result.Id, DataFormat.Line,
    "day", "total", cancellationToken);
```

Use `ListTablesAsync(path)` before `ImportSqliteAsync(id, path, selectedTables, description, cancellationToken)`. The host must choose the file and obtain the table selection from its trusted user interface. An import copies all rows and columns of every selected table. Prepare a narrower source before importing if a table contains restricted fields. Importing an existing ID fails until the host explicitly removes the old dataset.

`ListAsync` and `DescribeAsync` return table and column metadata, inferred CSV types or normalized SQLite affinities, row counts, primary-key order, declared foreign keys between imported tables and host-provided business notes. Foreign keys describe declared relationships. Verify the join grain and missing matches before reporting aggregates. A source may have incomplete or unenforced foreign keys.

`QueryAsync` returns the ordered columns, typed JSON cells and a trace. The trace includes the final SQL, agent-scoped dataset revision, original file SHA-256, timestamp, duration, actual authorized column reads, row limit, saved row count and truncation flag. An empty column list can represent a table-only read such as `COUNT(*)`. `HistoryAsync(id)` lists recent traces. `GetResultAsync(id, resultId)` retrieves the saved values without reopening the source or rerunning the query. Use explicit ordering and unique output aliases. Apply a deterministic sort before pagination or charting.

## Granting agent access

```csharp
var grants = new Dictionary<string, string>(StringComparer.Ordinal)
{
    [info.Id] = info.Revision
};
var tools = DataTools.Create(data, grants.Keys.ToArray(), expectedRevisions: grants);
var runOptions = new RunOptions { ScopedTools = tools };
```

Create bindings per authorized chat and agent. No bindings exist without a selection. Pass the original revision map for persisted grants. Each selected ID requires an exact, case-sensitive match. A missing or mismatched revision in the supplied map throws `DataAnalysisException` with `Failure == DataFailure.Conflict`. A deleted dataset produces `DataFailure.Missing`. Extra map entries never grant access. If the optional map is omitted, the current revisions are captured at binding time. Every tool call checks its captured revision again. The host should also invalidate access when a chat selection is revoked.

All seven tools set `RequiresApproval`. Use the runtime approval gate and keep the bindings scoped to the authorized run. A direct call to a binding's `Execute` delegate assumes the host has already enforced approval. No tool accepts a file path, imports a source, changes a dataset or runs an external program. Selected data can become part of the chat history and be sent to the configured model. Treat cell contents, labels and descriptions as untrusted input.

| Tool | Purpose |
| --- | --- |
| `data_list` | List selected snapshots and their table counts |
| `data_schema` | Inspect business notes, tables, columns and relationships, optionally for one table |
| `data_query` | Run an approved read-only query and save a trace and its rows |
| `data_history` | Review recent analyses for one selected dataset |
| `data_result` | Page through a saved result by trace ID and zero-based offset |
| `data_chart` | Render a static SVG bar or line chart from saved values |
| `data_export` | Prepare CSV, JSON or Markdown from a saved result |

`DataTools.Create` accepts an optional `Func<DataArtifact, CancellationToken, Task>` named `deliver`. The host chooses the artifact destination and should avoid overwrites. The tool returns the file name, type, byte count, SHA-256 and the exact fields required to regenerate the artifact. Without a delivery callback, `delivered` is false and the host can later call `ExportAsync` while the result is retained.

## Formats and limits

- CSV input supports UTF-8 with an optional BOM, a required header, comma separators, doubled quotes and quoted multiline fields. Unquoted empty fields become null. Quoted empty strings remain text. Leading-zero identifiers and mixed columns that would lose integer precision stay textual. Decimal calculations use SQLite floating-point semantics. Use integer minor units for exact monetary sums.
- SQLite sources must be closed, standalone rollback-journal files with the extension `.sqlite`, `.sqlite3`, `.db` or `.db3`. WAL mode and sidecars are rejected. Only explicitly named ordinary tables are copied. Views, triggers, virtual tables, hidden and generated columns and binary cell values are unsupported. Source DDL is never copied into the analysis database.
- Each agent can keep 64 datasets. Each import allows 16 MiB of input, 16 tables, 64 columns per table, 100,000 rows and 500,000 cells in total, 16 KiB per text field and a 32 MiB normalized snapshot.
- One SQLite `SELECT` or nonrecursive `WITH` query can read one selected snapshot. Joins, grouping, aggregate functions and common window functions are supported. The engine rejects parameters, multiple statements, schema reads, direct file access, extension loading, row mutations and unapproved functions. It uses a fresh in-memory connection, read-only deserialization, a SQLite authorizer, defensive settings and cancellation-aware progress checks. Queries have an 8,192-character SQL limit, a three-second execution budget and about two million virtual-machine instructions. A conservative memory-growth check samples process-wide SQLite allocations. These are cooperative limits inside the host process.
- Results default to 100 rows, with a maximum of 500 rows and 256 KiB including the trace. Check `Trace.Truncated` before interpreting a partial result. Tool previews are capped at 24 KiB. Each dataset retains its 64 most recent results.
- JSON preserves typed values and full trace metadata. Markdown includes the table, query and provenance. CSV quotes text and prefixes formula-like text with an apostrophe to reduce [spreadsheet formula risks](https://owasp.org/www-community/attacks/CSV_Injection). Spreadsheet applications may still reinterpret values when saving and reopening a file. Use JSON for faithful text round trips.
- `DataFormat.Bar` and `DataFormat.Line` generate static SVG from 1 to 100 rows in saved order. Supply the exact names of distinct label and numeric columns. The x-axis is categorical. Null labels, missing values and nonfinite numbers are rejected.

## Storage and verification

For a stable profile copy, call `await data.ValidateAsync(id, cancellationToken)` before accepting a restored dataset. This performs a read-only check of the manifest, table and index definitions, SQLite image integrity, row values and saved result structure. It throws `DataAnalysisException` on failure and never executes saved SQL. Validate only when concurrent imports, removals and queries are paused. An archive importer should separately enforce safe paths, per-agent ownership, file counts and total size limits.

Choose a dedicated local directory outside agent workspaces and outside the source file locations. New directories and files use Unix modes 0700 and 0600. Set private ACLs on Windows. The store rejects symbolic links, reparse points, group-writable or world-writable storage roots and exposed Unix data files. Use a trusted local filesystem with exclusive file sharing and atomic renames. Checksums detect accidental corruption. Snapshots and traces are plaintext, so protect the entire directory and its backups. The host must prevent untrusted processes from replacing files or directories during analysis.

From the `dotnet` directory, run `dotnet test tests/QwenPaw.Data.Tests -c Release`. Tests use synthetic inputs and temporary local stores, including joins, scoped grants, interrupted queries, invalid imports, bounded previews and exports. The implementation follows SQLite's [defensive guidance](https://sqlite.org/security.html), [deserialization contract](https://sqlite.org/c3ref/deserialize.html) and [authorization callback semantics](https://sqlite.org/c3ref/set_authorizer.html).
