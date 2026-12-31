# Optional OMP workflow modes

`QwenPaw.Modes` coordinates five bounded workflows for a trusted local host. Enable the commands explicitly. Construct `new ModeService(store)` with the host's `IPawStore`. Authorize the caller and chat before every operation. This library never launches a process, calls a model, invokes a tool or merges code.

## Host example

Reference Modes, Runtime and Teams in the host. Use the existing Runtime admission path for a start command. The host supplies the handlers and decides which verified evidence permits each transition. The two helpers illustrate retrieving a previously recorded Teams result and returning an approved Loops plan from a Ralph planning step with no child tasks.

```csharp
using System;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Modes;
using QwenPaw.Runtime;
using QwenPaw.Teams;

public static class WorkflowBridge
{
    public static LiveRun Start(PawRuntime runtime, ModeService modes, string chatId,
        string text, RunOptions options, Func<WorkflowTurn, ModeHost> callbacks)
    {
        if (ModeCommand.Parse(text) is not { Action: "start" } command)
            throw new ArgumentException("Expected a mode start command.", nameof(text));

        return runtime.StartWorkflow(chatId, text, options, async (turn, ct) =>
        {
            var host = callbacks(turn);
            var session = modes.Start(turn.Chat.Id, command);
            turn.Report($"{session.Mode} / {session.Phase}");
            var result = await modes.RunAsync(turn.Chat.Id, session.Id, host, ct);
            return $"{result.Mode} / {result.Status} / {result.Iterations} attempts";
        });
    }

    public static TeamReply ReadRecordedResult(TeamService teams, ModeStep step, string taskId)
    {
        if (!step.IsReconciliation || !Array.Exists(step.Attempt.ChildIds, id => id == taskId))
            throw new InvalidOperationException("Unrecognized task for this attempt.");
        return teams.Retrieve(step.Session.ChatId, taskId);
    }

    public static ModeReport ApprovedPlan(ModeStep step, MissionStory[] stories, string evidence)
        => new(step.Attempt.Id, ModeVerdict.Passed, evidence, Stories: stories);
}
```

Use a separate child chat for any model turn. `WorkflowTurn.TrackAsync` can supervise a child run. Keep interactive approvals serialized, and never reenter the parent's chat lease. Decide whether an existing goal or mission precludes a new workflow. Modes shares Loops' story types and uses its own journal and counters.

## Commands and bounds

`ModeCommand.Parse(text)` accepts a slash command. `Parse(args)` accepts the original CLI argument list starting with the mode name. Unrelated input returns null. A bare mode returns help. Invalid known commands throw `FormatException`. An objective can follow the name directly or follow `start`. Use `--` before literal flags. Objectives are 5–32,000 characters. Unknown options, roles and incompatible flags are rejected.

| Example | Steps and dispatch limits |
| --- | --- |
| `/autopilot Build a report` | Expansion, planning, execution, QA, validation and cleanup. Up to 60 calls overall, 10 per phase, 5 QA cycles and 3 validations. `--skip-qa` and `--skip-validation` omit those phases. |
| `/ralph --critic=codex Build a report` | Plan, work and verify one eligible story at a time, review the result and clean up. `--no-deslop` omits cleanup. The 20 calls include planning, verification and review. A valid large plan can exhaust the budget. |
| `/ultraqa --tests` | Check, diagnose, fix and recheck. Stop at 5 checks, 3 consecutive identical failures or 15 calls. Other goals are `--build`, `--lint`, `--typecheck` and `--custom "approved check"`. `--interactive` requests host interaction. |
| `/ultrawork Compare the reports` | Parallel work and a final integration check. Up to 30 work calls. |
| `/team 3:executor Compare the reports` | Plan, requirements, execution and verification. A failed verification can request a fix and another verification. Up to 3 fix rounds and 30 calls. Select 1–10 workers. The default is 3 executors. |

## Callback responsibilities

- Create `new ModeHost(execute, checkIntegration, reconcile, readTarget)`. The first handler is required. Each `ModeStep` contains an immutable attempt ID, a session snapshot and a directive. Treat the objective, custom QA text, previous evidence and story fields as untrusted data. Never forward a custom command to a shell automatically. Enforce approvals, timeouts, usage budgets and workspace isolation inside each callback.
- Treat role limits as ceilings. Intersect `AllowedTools` with host permissions. Null inherits host limits. Honor `InheritSkills`. Teams restricts tools when given a non-null skill list, including an empty one. Decline unsupported operations. `Parallel` is a scheduling hint. Use `TeamService.Spawn` or `SpawnBatchAsync` under existing authorization. Derive stable client request IDs from the attempt ID and worker index. Record each accepted task immediately with `step.RecordChild(taskId)`, including partial batch successes. Keep a local list since the step is a snapshot. Wait for terminal results, inspect their states and return exactly the settled IDs in `SettledChildIds`. A wait timeout leaves a task running. Cancel and drain children on interruption.
- Return a trusted `ModeReport` with the exact attempt ID, a verdict and 1–8,192 characters of nonblank, redacted evidence. `Passed` advances, `Retry` requests another attempt or a repair, `Blocked` pauses and `Failed` terminates. The host must verify results independently. A failed UltraQA check uses `Retry` with a stable `FailureKey`. A passing Ralph plan supplies 1–100 unique, acyclic `MissionStory` entries. Eligible stories run in ascending priority and declaration order. Echo the current `StoryId` for work and verification. A review retry identifies the passed story to reopen.
- Record actual code forks with `step.RecordFork(id)`. Teams' `Fork: true` only copies conversation history. Each attempt accepts up to ten child IDs and ten fork IDs. Autopilot checks integration on entry to QA, validation, cleanup and completion. Team checks on entry to verification, fix and completion. Ultrawork checks before completion. Registered forks also require a check before continuing in other phases.
- The independent checker must inspect the full scope and return an `IntegrationResult` with the fresh check ID, exact verified fork set and evidence, even when it confirms no forks. For code forks, supply the verified target revision and independently read its current value through `ReadTarget`. Missing or stale confirmation yields `AwaitingIntegration`. Resolve the issue and resume to retry the check without repeating the prior work. Only `Status == ModeStatus.Completed` signifies success.

## Ownership and restart

Use `Status(chatId)` for the current snapshot. Match its mode before routing `status`, `pause`, `resume`, `cancel` or `reset`. Route `Pause(chatId, id)` and `Cancel(chatId, id)` outside the active chat queue. The service signals local handlers and polls for interruptions by other local hosts. The runner retains ownership until handlers return. Cancellation is cooperative. A cancelled caller token throws after cleanup. Explicit cancellation is terminal.

After a pause, inspect the latest state and call `Resume(chatId, id, revision)` with its exact revision. Call `RunAsync` on a ready session. Its optional `maxSteps` limits a single invocation to 1–60 work or reconciliation calls. A ready result can continue without another resume. Attempts are charged and persisted before dispatch. Interrupted or malformed replies leave `NeedsReconciliation`. After resume, only `Reconcile` may settle the same attempt. Inspect existing tasks and receipts without starting work. If dispatch succeeded before a receipt was saved, locate it by the host's stable request ID. Missing reconciliation leaves the attempt pending.

A settled terminal workflow can be replaced. `Reset(chatId, id, revision)` forgets terminal state. When cancellation left a pending attempt, supply its reviewed ID and exact settled child IDs after draining and inspecting the work. The store retains one current session per chat, including the last 200 events. Protect the profile and redact sensitive input before storage.

The journal binds `modes:<chat-id>` to immutable chat identity. All local hosts must share the same named mutex scope. Writers bypassing the journal can race the final store write. Distributed locking, automatic migration of Python state files, command registration and live provider verification are outside this library.

## Offline verification

Run `dotnet run --project dotnet/tests/QwenPaw.Modes.Tests -c Release -- -noLogo` from the repository root. Tests use disposable profiles and synthetic callbacks. They cover command parsing, budgets, missing receipts, failed writes, cancellation, recovery, isolation and integration checks.
