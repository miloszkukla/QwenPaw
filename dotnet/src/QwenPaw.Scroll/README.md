# Scroll in the .NET runtime

Scroll controls what each request sends to the model. The saved conversation is the source of truth. The owner can still read and search the original desktop transcript when Scroll recall is limited. The native port follows the [upstream Scroll implementation](../../../src/qwenpaw/agents/context/scroll) and [context guide](../../../website/public/docs/context.en.md). It uses the same upstream Qwen tokenizer merges.

## Follow one turn

1. The runtime admits one writer per chat and saves the request. Each tool call and result is committed before the next model step. Aborted tool groups remain available for inspection and stay out of subsequent model input.
2. Before every model step, the runtime estimates the cost of the system instructions, selected tools, continuity information and live rows. It projects only the suffix after the last archived sequence. A model change resets the overflow margin.
3. At exactly 80% of the context budget the default policy does nothing. Above that threshold, optional Piccolo can shorten eligible older tool output. Scroll can also replace oversized results with previews and exact recovery pointers.
4. If pressure remains, Scroll keeps a suffix of complete user turns. It always retains the active request. The default tail budget is 10% of the context, subject to the upstream floor and 40,000-token cap. Manual compaction skips the optional decision model and can archive earlier turns even below the threshold.
5. The continuation summary and eviction index share one synthetic context message. Summary generation reserves output and safety space on the selected summary model. A failed or timed-out update leaves the original rows recoverable. An older summary may be marked stale.
6. If more space is needed, Scroll folds eligible older tool results and acknowledged reasoning. Only text results longer than 200 Unicode characters qualify. Inline media and results in the active turn require a provider acknowledgement for that exact row. The five newest tool results are protected from folding. The remaining context must fit below a safety margin of 5%, capped at 4,096 tokens. A failure reports `CONTEXT_UNFIT` instead of silently cutting the current request.
7. After a provider overflow, Scroll raises the estimate to at least the configured trigger. A retry requires a smaller request at or below that trigger. The correction survives restarts for the same model and context size. Provider-specific usage and summary calls are recorded separately.

Each chat stores its continuation state in the SQLite profile under `scroll:<chat-id>`. The original sequence numbers are durable. A model headline on the final line, such as `⟦ project constraints | agreed ⟧`, feeds the index and is hidden from the normal transcript. At ten blocks in one index tier, the nine oldest become one block of endpoint spans in the next tier.

The model sees a bounded directory. One headline can show up to 400 Unicode code points. A pair of milestones can show up to 200 each. A shortened headline ends with `...` within that limit. When the directory exceeds its budget, Scroll shows the first and last milestone of each block with up to 200 code points each, then a single recoverable sequence range if needed. The stored tiers and the owner's detailed view keep their full headlines. Switching to a smaller model can also hide a large summary from the current request. The stored index and summary remain available for inspection.

The summary model receives bounded, redacted excerpts in chronological order. Each long request, reply, tool call and result keeps both ends when space permits. Tool results carry a separate success or error flag. On small models, Scroll reserves up to a third of the evidence budget for replies and tool activity. Exact text remains in the archive. A reasoning omission is recorded only after a successful recount shows a smaller model input.

Automatic and manual summaries use the conversation’s selected model and reasoning preference unless a separate summary profile is set. When the selected transport and model support `off` or `none`, Scroll requests direct answers for the summary. The next normal turn keeps the conversation’s effort.

An attachment-only turn contributes its file name and media type to the summary evidence and structured search. Neither operation reads binary content as text. Use an exact tool replay to recover available tool attachments.

The Scroll prompt asks the model to use the summary and live turns before searching, to honor requests for no tool calls, and to omit retrieval labels for exact output formats. These are instructions to the model. To enforce a turn without tools, choose **Chat only** or pass `--no-tools`. That mode sends recent conversation without the Scroll banner or recall tool.

## Bring over a compacted chat

For trusted Python profiles, use the [reviewed checkpoint migration](../QwenPaw.Portability/README.md#resume-saved-scroll-context). It reconstructs current transcript and legacy indexes from native row addresses. Eligible summaries carry an **imported** label until replaced. Exact recall reads the original imported messages. The complete transcript remains available in either migration mode.

A parallel tool step in an imported transcript can have one public row per call. Scroll verifies the whole group, combines the calls for the model and keeps each receipt at its own sequence number. The live message count reflects the model view. The archived count includes every public row. For example, two adjacent calls with two results occupy four transcript rows and three model messages.

## Inspect retained history

Open **Context → Token breakdown**, type `/context`, or run `qwenpaw context <chat-id> --json`. The JSON report contains counts only. The text view also includes the saved summary and index.

`ScrollContextManager.Estimate(provider, token)` counts the saved conversation using the selected model's budget. It streams complete message groups through the same preview and folding rules as preparation, adds the archive banner, and includes the latest completed assistant reply. Inspecting never asks a model for a summary, marks a tool response as seen, or copies a conversation into a second index. The desktop discards results from a previous chat or model. It allows up to eight seconds for a background count.

The estimate does not predict the size of the next draft, instructions, workspace, selected tools or extra protocol overhead. A request can still trigger compaction. The last Scroll input estimate includes request overhead and any learned overflow margin. It can describe a manual compaction or a rejected input. It appears separately only when the provider, model and budget still match. Use `/usage` for model-reported usage.

## Choose the agent's prompt language

Scroll reads the host's saved agent persona when it opens a chat manager. The `language` field in `persona:<agentId>` selects Chinese for `zh` and older regional variants such as `zh-CN` and `zh-Hans`. Matching uses the upstream case-insensitive `zh` prefix. English is the fallback for Russian, unsupported values, missing settings and malformed JSON. The choice is independent of the desktop interface language.

The manager keeps the same language through a model request and a summary retry. The next manager picks up a changed setting, including after a restart. It renders new archive cues, recovery pointers and stale-summary warnings in that language. Existing summaries, headlines, tool results and transcript rows keep their original text. The five Markdown headings, `Status` values, `(none)`, `⟦ … ⟧`, sequence numbers, cursor format and `recall_history` arguments stay the same in both languages.

When integrating Scroll, append `manager.ModelGuidance` to the chat system instructions. For automatic and manual compaction, send `manager.SummaryInstructions` as a separate system message followed by the user prompt from `GenerateSummary`, with tools disabled. The evidence budget accounts for both messages, reserved output and the safety allowance. The static `ScrollContextManager.Guidance` remains available for English-only callers.

The [language tests](../../tests/QwenPaw.Runtime.Tests/ScrollLanguageTests.cs) cover selection, prompt boundaries and localized validation feedback. The [archive tests](../../tests/QwenPaw.Runtime.Tests/ScrollLanguageArchiveTests.cs) cover restart, smaller model contexts and exact tool recovery.

## Adjust model input and history pages

Choose **Models → Context → Scroll limits** or use these CLI settings for the current agent.

| Command | Effect |
| --- | --- |
| `qwenpaw scroll preview 50000` | Enable previews for ordinary long tool results, counting the recovery pointer in the byte limit. Accepts 512 to 4,000,000 UTF-8 bytes. |
| `qwenpaw scroll preview off` | Stop trimming long tool text on input. Use `on` to reapply the previous size. |
| `qwenpaw scroll page 12000` | Limit a history response to 512 through 100,000 UTF-8 bytes. |
| `qwenpaw scroll timeout 300` | Limit summary preparation, generation and retry together. Accepts positive seconds up to 3,600, including fractions. |

The history renderer keeps room for its own cursor. A permitted recall page can be longer than the ordinary tool preview so the model can still read later pages. Tool previews leave original text untouched. Disabling them can make an active turn exceed the model context budget. Independent decision previews and pressure folding still apply. The model checks the current agent’s history permissions before each recall call, including an outstanding continuation.

## Retain longer local results

Run `qwenpaw scroll long-results on` or select **Keep longer file and command results in chat history** under **Models → Context → Scroll limits**. Use `off` to stop extending new results. The preference is per agent and defaults to off. This setting can increase the size and sensitivity of your profile, chat exports and backups.

- With Scroll and `recall_history` available, a direct `read_file` or approved `execute_shell_command` in a local interactive conversation can retain up to 1,000,000 UTF-16 code units. A requested file range still limits the read. The workspace checks for credentials and marks output truncated beyond the capture limit. Commands with private shell variables, batch children, noninteractive turns and workspaces attached to external memory keep their normal limits.
- Foreground results go into the existing SQLite tool row. Moving a command to the background stores the result in its owned task. No recovery step opens a file from a path in a model response. Native migration preserves available upstream previews. It does not follow paths in legacy truncation notices, which can refer to unrelated files.
- Extended text over 24,000 UTF-8 bytes always gets a recovery pointer. Its preview uses the smaller of the agent's preview limit and one quarter of the model's context size in bytes, bounded to 512–24,000 bytes. Turning off ordinary pruning leaves this limit in place. Chat modes without Scroll use a short omission notice for extended results.
- Expand a long result in the desktop transcript to save the captured text. Use `recall_tool` for the original bytes of the captured text after replacing or removing the source. Normal history scope and retention limits apply.

## Recover the original evidence

In the desktop context panel, use **Range** for an indexed sequence such as `12–18`, **Tool** for a call ID, **Sessions** for past conversations and **Search** for keywords. These reads run off the UI thread and can be cancelled. The CLI examples use a chat ID from `qwenpaw chats list`.

```sh
qwenpaw context "$chat"
qwenpaw compact "$chat" "Keep the outstanding design decisions"
qwenpaw history "$chat" search deployment OR release
qwenpaw history "$chat" search --from 2026-01-01 --to 2026-01-31 --kind tool_result --limit 5
qwenpaw history "$chat" search --on 2026-01-12 --session "$session" --json
qwenpaw history "$chat" expand 12 18
qwenpaw history "$chat" tool call-7 --seq 26
qwenpaw history "$chat" sessions
qwenpaw history "$chat" session "$session" --lo 12 --hi 36
qwenpaw history "$chat" agents
qwenpaw history "$chat" days 2024-02-28 2024-03-01 --inclusive
```

Expand **Filters** to narrow the results. Search uses inclusive UTC dates. A date alone is sufficient. Choose model responses (`model_turn`), tool results (`tool_result`) or context messages (`context_msg`) to restrict which rows can match. A match includes the surrounding turn. **Search** and **Sessions** return up to 10 matches by default. Change the limit to a whole number between 1 and 100. The optional **Tool result sequence** distinguishes repeated call IDs.

Copy a session ID from **Sessions** to scope a search, range, tool result or SQL query. For a local chat with cross-agent access enabled, enter an agent ID or `*` in the agent field. CLI equivalents are `--source-agent <id>` and `--all-agents`. SQL stays within the current agent. Cross-agent access never widens the scope of a remote participant.

For structured reads, `--json` returns `text`, `next_cursor` and attachment metadata. To continue, repeat the same command with `--cursor <value>`. A cursor belongs to the query and its snapshot. If the underlying history changes, start again. Put literal search terms that begin with two hyphens after `--`. Date arithmetic returns a single result.

The structured model tool is `recall_history`. It supports the following operations.

| Operation | Arguments | Behavior |
| --- | --- | --- |
| `expand` | `lo`, `hi` or `seq` | Read a sequence range. The default is this chat. |
| `recall_tool` | `tool_call_id`, optional `seq` | Recover the tool request and result. Use the result sequence to distinguish repeated provider IDs. |
| `search` | `query`, `k`, optional kind and date filters | Return matching sequences with the surrounding turn. Separate alternatives with uppercase `OR`. Terms within a group must all match. |
| `sessions` | `k`, optional `session_id` | List recent conversations with retained row counts and first and last sequence numbers. |
| `session` | `session_id`, optional `lo` and `hi` | Read one named conversation in sequence order. |
| `agents` | `k`, optional `session_id` | Count sessions and retained rows for each permitted agent with local history. |
| `days_between` | `start`, `end`, optional `inclusive` | Calculate signed calendar days using the written ISO dates. |

To read a past session, copy its exact ID from **Sessions**, then use **Filters → Read session**. **Agent counts** summarizes the selected scope. The structured operations replace the upstream Python helpers `ms.session()` and `ms.agents()`. Choose the source agent when multiple agents use the same session ID. An explicit all-agent read merges up to 32 matching conversations in sequence order. Each lookup checks the current grants and retention limits again.

The model's session listing and replay leave out its active turn so calling the tool does not move the cursor. An owner inspecting an idle conversation can read its latest completed turn. Counts refer to stored rows, including tool receipts. Interrupted partial rows never count. Named replay shares the normal UTF-8 page limit and one eight-second scan budget per lookup. For very long sessions, the last page of a partial result gives the next lower sequence bound for a fresh read.

Search skips the active model turn, incomplete responses and the recall tools’ own calls and results. Exact tool replay and expansion intentionally read original rows. Use the returned `next_cursor` with the same arguments. Cursors are bound to the operation, reader, parameters and snapshot. If the underlying history changes, restart the query. A repeated model page in the same turn is rejected.

The archive index and generated separators in structured history use LF on every OS. Saved text keeps its original line endings, including CRLF. A matching CLI query can continue on another machine after transferring the same snapshot with the same IDs and access settings. Restart queries begun with an earlier Windows build. The desktop’s localized display pages use separate cursors.

For word searches, `blue AND hat` is equivalent to `blue hat`. Use `blue NOT red` to exclude a term. Chinese, Japanese and Korean queries use literal whitespace-separated substrings and uppercase `OR`, preserving punctuation within terms. Matched turns share a budget of 1,000 rows and 4 MiB of text and tool arguments. A partial result includes the affected sequence range for `expand`.

By default, local search stays with the current agent’s owner-initiated local console chats. A local operator can enable wider structured reads in **Models → Context → Recall access** or with `scroll cross-agent on`. A model must then request an `agent_id` or set `all_agents`. Scheduled, background and channel sessions stay isolated in both directions.

## Limit how far back Scroll can read

`ScrollOptions.HistoryRetentionDays` accepts whole numbers from 0 to 36,500. New and existing native profiles default to 0 for unlimited recall. To limit an agent to 30 days while keeping its other settings, use the following code.

```csharp
var options = ScrollOptions.Load(store, agentId);
(options with { HistoryRetentionDays = 30 }).Save(store, agentId);
```

Each read uses one UTC instant. A 30-day window keeps messages created at or after that instant minus 30 full days. Expired rows stay out of structured search and its surrounding turns, exact ranges, tool replay, attachments, session lists and the SQL history projection. The same rule applies in Scroll’s display and CLI inspectors. A retained tool result can appear without an older request. An expired result cannot return its attachments. Sessions with no retained completed rows disappear from a limited listing.

For cross-agent reads the shorter nonzero limit wins. The reader also rechecks saved limits on each call, so a stricter setting can take effect during a running turn. A continuation whose results have changed must restart. Both `ScrollContextManager` and `RecallHistory` accept an optional `TimeProvider` for deterministic reads.

**This is a recall limit. It does not delete data.** The upstream Python agent can purge its separate history database. The native port preserves the owner’s original messages and durable sequence numbers. Active model context, existing summaries, index entries and previously returned content, including this turn’s saved SQL results, can still contain older information. A new turn with the limit set to 0 can again recall the original rows. Use the profile’s deletion controls when removal is required.

## Analyze history without a Python runtime

Choose **Context → Analyze history** or submit a read-only query from the CLI.

```sh
qwenpaw history "$chat" sql "SELECT role, count(*) AS messages FROM history GROUP BY role"
qwenpaw history "$chat" sql "SELECT seq, tool_name, content_bytes FROM history WHERE clipped=1 ORDER BY content_bytes DESC LIMIT 10"
```

Use `--session`, `--lo` and `--hi` to narrow the projection. The model receives this separate `recall_history_sql` tool only when a local operator enables `scroll queries on` and the chat uses full interactive tools with Scroll. **Chat only** and **Scroll only** omit the SQL tool. Turn it off with `scroll queries off`. This setting controls model access. The local user can run the read-only inspector directly.

The `history` table contains `seq`, `session_id`, `created_at` (UTC), `role`, `kind`, `content`, `content_bytes`, `clipped`, `tool_name`, `tool_call_id` and `is_error`. It includes up to 8,192 UTF-8 bytes of message text per row. Use structured recovery for full text. It omits hidden reasoning, attachment bodies, partial rows and recall echoes. Model reads also omit the active turn. SQL stays within the current agent even if wider structured recall is on.

Each query runs on a private in-memory projection. The profile database is never attached. The [data query engine](../QwenPaw.Data/Analysis.cs) permits a single read-only SELECT, checks table and column access, and bounds memory, operations, time and result size. Files, extensions, arbitrary Python and writes to SQLite are unavailable. A model can supply `save_as` to retain up to four complete result tables for the current turn. No scratch state is written to the profile. For example, a first call can save the results of `SELECT seq FROM history WHERE content LIKE '%deployment%'` as `matches`. A second call can run `SELECT content FROM history JOIN matches USING(seq)`.

While the same turn is running, the model can inspect its saved results through `recall_history_sql`. Send an inspection request without SQL. These operations only return metadata about that turn's scratch tables. The current conversation must still be accessible.

| Request | Result |
| --- | --- |
| `{"op":"tables"}` | Saved table names in ordinal order |
| `{"op":"digest"}` | Each name, row count and column names. If the names of all columns do not fit, `truncated` is true and the column lists are omitted. |
| `{"op":"schema","table":"matches"}` | Column definitions and `next_offset`. Supply that value as `offset` to read more columns. Scratch columns have no declared type, primary key or non-null constraint. |

SQL and metadata use the same recall page budget. If a column name or a row cannot be stored and inspected safely, that save fails and earlier tables stay usable. The scratch tables disappear at the end of the turn. The ordinary tool calls and responses remain part of the chat transcript.

## Verification

The [offline reference tests](../../tests/QwenPaw.Runtime.Tests/Fixtures/Scroll/README.md) compare the native tokenizer, tier checkpoints and Unicode directory views with saved results from upstream. They run in the standard .NET suite. An optional audit replays the same examples through the original Python implementation.

The [Scroll tests](../../tests/QwenPaw.Runtime.Tests/ScrollTests.cs) cover compaction boundaries, tier rollover and headline parsing. [Recovery tests](../../tests/QwenPaw.Runtime.Tests/ScrollRecoveryTests.cs) cover overflows, interrupted tool groups, restarts and model changes. [Recall tests](../../tests/QwenPaw.Runtime.Tests/ScrollRecallParityTests.cs) cover cursor safety, scoped reads, search budgets and token counts from the bundled tokenizer. The [analysis tests](../../tests/QwenPaw.Host.Tests/HistoryAnalysisTests.cs) cover access, cancellation, bounded Unicode previews and scratch lifetime.

The following explicit smoke tests use a signed-in Codex CLI and its account allowance. They use isolated, disposable QwenPaw profiles with synthetic history.

```sh
dotnet run --project tests/QwenPaw.Live -c Release -- codex
dotnet run --project tests/QwenPaw.Live -c Release -- codex --summary
dotnet run --project tests/QwenPaw.Live -c Release -- codex --summary-outcome
dotnet run --project tests/QwenPaw.Live -c Release -- codex --summary-zh
dotnet run --project tests/QwenPaw.Live -c Release -- codex --sql
dotnet run --project tests/QwenPaw.Live -c Release -- codex --scratch
dotnet run --project tests/QwenPaw.Live -c Release -- codex --visual
```
