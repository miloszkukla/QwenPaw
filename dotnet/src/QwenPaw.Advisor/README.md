# QwenPaw.Advisor

This .NET 11 library implements [Advisor Mode](../../../src/qwenpaw/modes/advisor/) using only QwenPaw.Core. A worker can request a plan, ask a strategy question or receive a progress check after tool failures. A host-supplied callback runs the advisor model without tools. The host owns chat activation, provider selection, credentials, usage accounting and worker approval policy.

## Host integration

Create one `AdvisorSession` per authorized agent and chat. Reuse it across turns. Call `StartRun` once per worker turn with effective options and bounded, authorized workspace text. The library treats the workspace listing and project guidance as strings. It never opens workspace files.

```csharp
using QwenPaw.Advisor;
using QwenPaw.Core;

var session = new AdvisorSession(agentId, chatId, privateTranscriptRoot);
var options = new AdvisorOptions(Enabled: true, AdvisorProviderId: "coach").Validate();
var run = session.StartRun(options, SendAdvisorAsync, workspaceListing, projectGuidance, ShowProgress);
```

The `AdvisorModel` delegate takes an `AdvisorRequest` and a cancellation token and returns `Task<AdvisorReply>`. Send `request.Messages` or the separate `request.System` and `request.Prompt` without appending worker history or exposing tools. Return the final answer, optional token usage and model name. The host can forward visible answer fragments with `request.ReportDelta(text)`. Keep reasoning private.

Before each worker model call, including the first, pass the current chat history and available tools to the same run.

```csharp
var decision = await run.BeforeStepAsync(history, tools, cancellationToken);
if (decision is { Inject: true })
{
    await PersistMessagesAsync(decision.Messages, cancellationToken);
    history.AddRange(decision.Messages);
}
```

- A null decision means no model call. A decision can report a failed plan or a review with no injection. Store the returned assistant call and matching tool result together in order. These pairs already contain the result and require no tool execution.
- Register `AdvisorRun.ConsultTool` when `run.CanConsult` is true. Dispatch only `consult_advisor` to `await run.ConsultAsync(call, cancellationToken)`. It returns an ordinary tool result with the original call ID. The input must contain exactly one nonblank `question` of up to 2,048 characters. The synthetic review name `consult_advisor_followup` has no callable tool.
- Pass stable tool call IDs across history reloads. The first step treats old results as a baseline. Later steps ignore replayed results, including repeated context refreshes. Missing call IDs fall back to message IDs. A batch produces at most one review. At 8,192 distinct result IDs the run stops scanning for further reviews.
- The optional observer receives `Started`, `Delta`, `Retrying`, `Completed` and `Failed` signals. Handle signals promptly and marshal UI updates onto the UI thread. Fragments are limited to 8,192 characters per attempt and may contain sensitive text. Keep them out of logs. Observer exceptions do not interrupt the worker.
- `AdvisorPrompts`, `AdvisorFailureDetector` and `AdvisorTrigger` expose the text and intervention helpers independently. A standalone trigger is mutable and belongs to one run.

## Settings and behavior

`Enabled` defaults to false. The host decides whether to activate the mode for the selected chat. Plan, follow-up and on-demand advice each have an independent switch. `ResolveAdvisor` chooses the configured advisor provider or the primary provider. `ResolveWorker` prefers an explicit request, then the worker override, the subagent provider and finally the primary provider. The host applies `AdvisorThinking`, which accepts `inherit`, `off` (default), `low`, `medium` or `high`. Validate options before persisting them. `StartRun` validates them again.

| Operation | Behavior |
| --- | --- |
| Opening plan | Generated on the first real user request, then reused for that conversation. Model failures retry up to three total attempts with two- and four-second delays. Empty plans also retry. A failed plan can be attempted again next turn. |
| Progress check | Defaults to three consecutive failures or four failures in ten tool calls. Each check clears the counters, observes the configured cooldown of zero or more subsequent calls and consumes one of three default interventions per run. Repeated failures with equivalent JSON arguments are marked as stuck. |
| Verdict | Accepts a separate first line of `CONTINUE` or `ADJUST`, case-insensitively and with optional Markdown bold. An adjustment requires text on a later line. Malformed verdicts retry up to three total attempts. Only a valid adjustment reaches the worker. |
| Consultation | Up to 32 by default, configurable from zero through 256 across turns. A valid attempted question consumes one slot, including on failure. Successful consultations reset the failure counters. Disabled, exhausted or unavailable advice lets the worker continue. |
| Deadline | Applies to a whole exchange including retries. The default is 90 seconds, configurable from one to 600 seconds. Caller cancellation propagates. A callback ignoring cancellation may continue outside the run, but its late reply cannot mutate the session. |

Concurrent runs on one session serialize model calls and share a single plan and consultation budget. Call `session.Reset()` to cancel active and queued calls, invalidate prior runs, forget the plan and restore the budget. Create a fresh run after resetting.

## Privacy and transcripts

The advisor can receive the latest task, workspace listing, project guidance, worker tool descriptions and recent text, including tool inputs and outputs. The default recent window is 20 blocks, configurable from one to 200, with a combined 16,384-character cap. Attachments, private reasoning, tool signatures and system messages are excluded. Common credential fields are masked on a best-effort basis. Select a trusted endpoint and remove sensitive context at the host boundary before enabling the mode.

Omit `transcriptRoot` for memory-only operation. Otherwise use a dedicated private local directory outside agent workspaces. The library writes a plaintext JSON snapshot under `agent-<hash>/chat-<hash>.json` using SHA-256 over each exact UTF-8 identifier. The snapshot itself contains the IDs, current plan, consultation count and recent exchanges with usage and trigger metadata. Each exchange stores at most 4,096 prompt characters and 8,192 answer characters. The window retains up to 64 exchanges or 128 Ki characters of content. Files are limited to 1 MiB.

Writes replace the snapshot atomically. New Unix directories use mode 0700 and files use 0600. Group- or world-writable storage directories and symlinked paths are rejected. Set a private ACL on Windows. The host should prevent concurrent writers or directory changes by other processes. `TranscriptWriteFailed` reports a failed write without disrupting chat. Reset attempts to write an empty snapshot. Failed writes may leave an older snapshot in place. The library never reloads a transcript, so a new session starts with a fresh allowance and no plan.

## Verification

Run `dotnet test tests/QwenPaw.Advisor.Tests -c Release` from the `dotnet` directory. The suite uses scripted model replies and disposable local directories. It covers shared budgets, cancellation, stale callbacks, retries, history refresh deduplication, intervention rules, strict verdicts, prompt limits, transcript isolation and failed writes.
