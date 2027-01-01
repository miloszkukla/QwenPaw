# Conversation token usage

`get_token_usage` accepts an empty JSON object in any turn that already
permits this tool. It returns exactly `{"input":0,"output":0}` with the
all-time counters for that conversation. Both keys use 64-bit totals.
Disabling the tool or workspace still removes the binding.

An interactive local owner chat with full tools also accepts these filters.

| Argument | Meaning |
| --- | --- |
| `days` | Integer from 1 to 365. The default is 30 calendar days including today. |
| `provider_id` | Exact provider ID, up to 128 UTF-16 code units. |
| `model_name` | Exact model name, up to 256 UTF-16 code units. |
| `scope` | Defaults to `chat`. Only an explicit `agent` selects all chats of the current agent, including archived chats. This requires a host report callback. |

The filters intersect. Labels are case sensitive. Blank names, control
characters, surrounding whitespace, extra or duplicate keys and requests
over 4,096 UTF-16 code units are rejected. The model cannot specify an
agent ID, chat ID or time zone. Tool execution checks the same permissions
as schema selection. Unattended, remote, selected-tool, command-only,
delegation-disabled, budget-limited and context-restricted turns receive
only the empty form if the tool is available.

For example, `{"days":1}` requests today's chat usage.
`{"scope":"agent","provider_id":"primary","model_name":"small"}` requests
the current agent's matching usage over the last 30 calendar dates.

## Reading the result

Filtered results contain `input`, `output`, `cached`, `total`, `runs`,
`scope`, `from`, `to` and `timezone`. The two dates are inclusive. Total
tokens add input and output once. Cache reads are reported separately.
`by_model` includes the eight largest provider and model pairs in descending
order of total tokens. `by_date` includes the seven most recent represented
dates in chronological order. `omitted_models` and `omitted_dates` report
the number of groups beyond these limits. Totals cover every matching group.

The [native report](../QwenPaw.Storage/USAGE.md) counts distinct matching
runs. A run can include several model requests, purposes, or dates. The
tool sums the attributed usage slices for fallback, Scroll and other
purposes without adding a run aggregate a second time. A run without
reported counters, including the current turn, can count with zero tokens.
No prompts, run records, chat IDs, agent IDs or stored errors are returned.

## Host integration

Set these properties in the `PawRuntime` initializer. The host resolves
the active profile's time zone on each filtered call. Standalone runtimes
use UTC and can compute chat-only reports from `IPawStore.Runs(chatId)`.

```csharp
UsageTimeZone = () => TimeZone,
QueryTokenUsage = async (q, ct) =>
{
    var report = await Store.UsageReportAsync(new(q.AgentId, q.ChatId, q.From, q.To,
        q.ProviderId, q.ModelName, TimeZone: q.TimeZone), ct);
    ct.ThrowIfCancellationRequested();
    return new TokenUsageReport(report.Runs, report.Daily.Select(d =>
        new TokenUsagePoint(d.Date, d.ProviderId, d.Model,
            d.InputTokens, d.OutputTokens, d.CachedTokens)).ToArray());
}
```

The callback must apply both identity filters exactly. A null chat ID
still requires the specified agent. The model only sees aggregate fields,
so the runtime relies on the host to isolate the source records.
`UsageReportAsync` reads a cancellable SQLite snapshot. Custom report
providers should also observe the token throughout the query.
`UsageClock` defaults to `TimeProvider.System` and can be replaced in tests.
The tool rejects inconsistent counters, rows outside the requested filters,
more than 65,536 points or more than 4,096 distinct provider and model
pairs. Narrow the date range or filters for a large report.
