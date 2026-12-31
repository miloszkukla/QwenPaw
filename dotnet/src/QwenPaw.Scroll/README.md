# Scroll in the .NET runtime

Scroll controls what each request sends to the model. The saved conversation is the source of truth. The user can always inspect older rows in **Chat → Context** or with `qwenpaw history`. The native port follows the [upstream Scroll implementation](../../../src/qwenpaw/agents/context/scroll) and [context guide](../../../website/public/docs/context.en.md). It uses the same upstream Qwen tokenizer merges.

## Follow one turn

1. The runtime admits one writer per chat and saves the request. Each tool call and result is committed before the next model step. Aborted tool groups remain available for inspection and stay out of subsequent model input.
2. Before every model step, the runtime estimates the cost of the system instructions, selected tools, continuity information and live rows. It projects only the suffix after the last archived sequence. A model change resets the overflow margin.
3. At exactly 80% of the context budget the default policy does nothing. Above that threshold, optional Piccolo can shorten eligible older tool output. Scroll can also replace oversized results with previews and exact recovery pointers.
4. If pressure remains, Scroll keeps a suffix of complete user turns. It always retains the active request. The default tail budget is 10% of the context, subject to the upstream floor and 40,000-token cap. Manual compaction skips the optional decision model and can archive earlier turns even below the threshold.
5. The continuation summary and eviction index share one synthetic context message. Summary generation can use a separate model. The summary is bounded and checked against evidence. A failed or timed-out update leaves the original rows recoverable. An older summary may be marked stale.
6. If more space is needed, Scroll folds eligible older tool results and acknowledged reasoning. It can fold older results in the active turn only after the provider has received them. The five newest tool results are protected from folding. The remaining context must fit below a safety margin of 5%, capped at 4,096 tokens. A failure reports `CONTEXT_UNFIT` instead of silently cutting the current request.
7. A provider overflow triggers one recovery attempt with a larger margin. Provider-specific usage and summary calls are recorded separately.

Each chat stores its continuation state in the SQLite profile under `scroll:<chat-id>`. The original sequence numbers are durable. A model headline on the final line, such as `⟦ project constraints | agreed ⟧`, feeds the index and is hidden from the normal transcript. At ten blocks in one index tier, the nine oldest become one block of endpoint spans in the next tier.

## Recover the original evidence

In the desktop context panel, use **Range** for an indexed sequence such as `12–18`, **Tool** for a call ID, **Sessions** for past conversations and **Search** for keywords. These reads run off the UI thread and can be cancelled. The CLI examples use a chat ID from `qwenpaw chats list`.

```sh
qwenpaw context "$chat"
qwenpaw compact "$chat" "Keep the outstanding design decisions"
qwenpaw history "$chat" search deployment OR release
qwenpaw history "$chat" expand 12 18
qwenpaw history "$chat" tool call-7
qwenpaw history "$chat" sessions
```

The structured model tool is `recall_history`. It supports the following operations.

| Operation | Arguments | Behavior |
| --- | --- | --- |
| `expand` | `lo`, `hi` or `seq` | Read a sequence range. The default is this chat. |
| `recall_tool` | `tool_call_id`, optional `seq` | Recover the tool request and result. Use the result sequence to distinguish repeated provider IDs. |
| `search` | `query`, `k`, optional kind and date filters | Return matched sequences with the surrounding turn. Terms within a group are ANDed. Separate groups with OR. |
| `sessions` | `k`, optional `session_id` | List recent conversations within the authorized scope. |
| `days_between` | `start`, `end`, optional `inclusive` | Calculate signed calendar days using the written ISO dates. |

Search skips the active model turn, incomplete responses and the recall tools’ own calls and results. Exact tool replay and expansion intentionally read original rows. Use the returned `next_cursor` with the same arguments. Cursors are bound to the operation, reader, parameters and snapshot. If the underlying history changes, restart the query. A repeated model page in the same turn is rejected.

By default, local search stays with the current agent’s local console chats. A local operator can enable wider structured reads in **Models → Context → Recall access** or with `scroll cross-agent on`. A model must then request an `agent_id` or set `all_agents`. A remote channel participant cannot widen scope.

## Analyze history without a Python runtime

Choose **Context → Analyze history** or submit a read-only query from the CLI.

```sh
qwenpaw history "$chat" sql "SELECT role, count(*) AS messages FROM history GROUP BY role"
qwenpaw history "$chat" sql "SELECT seq, tool_name, content_bytes FROM history WHERE clipped=1 ORDER BY content_bytes DESC LIMIT 10"
```

Use `--session`, `--lo` and `--hi` to narrow the projection. The model receives this separate `recall_history_sql` tool only when a local operator enables `scroll queries on` and the chat uses full interactive tools with Scroll. **Chat only** and **Scroll only** omit the SQL tool. Turn it off with `scroll queries off`. This setting controls model access. The local user can run the read-only inspector directly.

The `history` table contains `seq`, `session_id`, `created_at` (UTC), `role`, `kind`, `content`, `content_bytes`, `clipped`, `tool_name`, `tool_call_id` and `is_error`. It includes up to 8,192 UTF-8 bytes of message text per row. Use structured recovery for full text. It omits hidden reasoning, attachment bodies, partial rows and recall echoes. Model reads also omit the active turn. SQL stays within the current agent even if wider structured recall is on.

Each query runs on a private in-memory projection. The profile database is never attached. The [data query engine](../QwenPaw.Data/Analysis.cs) permits a single read-only SELECT, checks table and column access, and bounds memory, operations, time and result size. Files, extensions, arbitrary Python and writes to SQLite are unavailable. A model can supply `save_as` to retain up to four complete result tables for the current turn. No scratch state is written to the profile. For example, a first call can save the results of `SELECT seq FROM history WHERE content LIKE '%deployment%'` as `matches`. A second call can run `SELECT content FROM history JOIN matches USING(seq)`.

## Verification

The [Scroll tests](../../tests/QwenPaw.Runtime.Tests/ScrollTests.cs) cover compaction boundaries, tier rollover, headline parsing, overflow, interrupted tool groups, cursor safety, scoped recall and recovery. The [analysis tests](../../tests/QwenPaw.Host.Tests/HistoryAnalysisTests.cs) cover access, cancellation, bounded Unicode previews and scratch lifetime.

The following explicit smoke tests use a signed-in Codex CLI and its account allowance. They use isolated, disposable QwenPaw profiles with synthetic history.

```sh
dotnet run --project tests/QwenPaw.Live -c Release -- codex
dotnet run --project tests/QwenPaw.Live -c Release -- codex --summary
dotnet run --project tests/QwenPaw.Live -c Release -- codex --sql
dotnet run --project tests/QwenPaw.Live -c Release -- codex --visual
```
