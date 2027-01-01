# Agent statistics

Use the signed-in owner's selected agent ID for a scoped report.

```csharp
var end = DateOnly.FromDateTime(DateTime.UtcNow);
var start = end.AddDays(-29);
AgentStatsSummary report = await store.AgentStatsAsync(agentId, start, end, token);
AgentStatsTotals totals = report.Totals;
IReadOnlyList<AgentStatsDay> days = report.Daily;
IReadOnlyList<AgentChannelStats> channels = report.Channels;
```

`AgentStatsAsync` requires a nonblank, case-sensitive ID. An unknown ID gives
an empty report. Both endpoints are inclusive UTC calendar dates. Reversed
ranges and ranges over `PawStore.AgentStatsMaxDays` (365 days) throw
`ArgumentOutOfRangeException`. Every date has a bucket, in ascending order,
including days with no activity. Pass a cancellation token to stop the read.

The host must authorize access to the agent before calling the store. A
scoped report never includes an all-agent overlay. Only after an explicit
owner request may the host call
`await store.OverallAgentActivityAsync(start, end, token)`. This separate
query returns `IReadOnlyList<AgentActivityDay>` containing only the date,
model calls and tool calls across this profile. Each call uses its own
read-only SQLite snapshot. Concurrent activity can change totals between calls.

## What the counters measure

| Counter | Source |
| --- | --- |
| Chats | Chat records created during the period, including empty chats. |
| ActiveSessions | Distinct chats containing any dated message with a recognized role, including system and tool messages. A session active on several dates counts once in the period total. |
| UserMessages and AssistantMessages | Stored messages of the corresponding role, including saved partial replies and continuation messages. TotalMessages adds these two counts. |
| ToolCalls | Individual requests in the tool-call arrays of settled assistant messages. Results, text mentioning a tool, attachments and partial replies contribute zero. A denied request still counts. This measures requests, without claiming successful execution. |
| ModelCalls | Usage slices with positive input or output tokens. A legacy run with a positive aggregate and no slices contributes one. Actual attempts with unreported usage are unknown. |
| InputTokens and OutputTokens | Reported prompt and completion tokens. TotalTokens adds these two counters once. |
| CachedTokens | Reported cache reads, kept separate. No entry means zero observed reads. Native storage lacks a cache-observed flag and an eligible-input denominator, so CacheEligibleInputTokens and CacheHitRate are null. |

Channels include active sessions only, sorted by channel name. Blank, control
character or oversized channel values fall under `unknown`. Chats with the
same external session name may be separate records for different users or
channels. Archived chats are included. Deleting a chat removes its messages
and usage. Replacing history retains the separately stored run accounting.

Forked chats keep their own message counts. A copied request keeps its
message ID and has no new run. While its parent retains that ID under the
same agent, the request counts only on the parent. Deleting or replacing the
parent history can remove that evidence of a copy. Forks do not copy usage.

## Attribution and limits

Every reported [usage slice](USAGE.md) contributes once at its recorded
time, including primary, fallback, Scroll and other recorded purposes.
Missing slice timestamps fall back to the run start. A run with slices
never also adds its aggregate. Legacy aggregates use the run start and
cannot recover the original number of model calls. Counts include recorded
usage for failed, interrupted and in-progress runs. Missing or zero usage
does not fabricate a call. Invalid, negative and out-of-range individual
token counters contribute zero. Totals use 64-bit integers.

The report streams stored message bytes through bounded buffers. It never
deserializes the conversation or decodes attachments. A large attachment can
still require disk I/O. A request requires nonblank string IDs and names
and a string argument field. Identity strings over 1,024 encoded bytes
are ignored. Malformed records, unrecognized roles, ambiguous duplicate
fields and invalid dates cannot create extra requests. Timestamps with
offsets are converted to UTC. Offset-free ISO dates and timestamps use UTC.
The result excludes message content, user and chat IDs, run IDs, request
names and arguments, provider details and attachment data.
