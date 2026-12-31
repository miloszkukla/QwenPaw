# Goal, mission and normal loop controls

`LoopService` uses the native `IPawStore`. The library makes no network requests and executes no tools, shell commands or provider calls. The host chooses each callback and enforces all permissions.

## Host integration

1. Construct `new LoopService(store)`. Use the caller's authorized chat ID for every operation. Use `LoopCommand.Parse(text)` on slash commands or `LoopCommand.Parse(args)` on the original CLI argument list starting with `goal` or `mission`. Unrelated input returns null. Invalid loop options throw `FormatException`.
2. Call `CreateGoal(chatId, command.Objective!, command.Budget())` or `PlanMissionAsync(chatId, command.Objective!, planner, command.VerificationInstructions, command.Budget(), ct)`. A prebuilt plan can go through `CreateMission`. Only one session may be active per chat.
3. Display `LoopText.Progress(plan)` in a plain text control. It includes every story, dependency, description, criterion, verification detail and budget. A mission must pass explicit human review before `ConfirmMission(chatId, plan.Id, plan.Revision)`. Only accept confirmation from an authorized user action. A worker, verifier or planner cannot grant permission.
4. Call `RunAsync(chatId, session.Id, worker, verifier, ct)` on a ready session. Keep the UI responsive and route any required approvals through the host's normal exact tool approval path. An unattended host must deny actions it cannot approve safely.
5. For progress use `Status(chatId, loopId)` and `LoopText.Progress`. For history use `LoopText.History(service.List(chatId).Where(s => s.Mode == command.Mode))`. When resolving an omitted ID, select a session of the requested mode and verify the mode before acting. `Status(chatId)` alone selects the active or most recent session across both modes.
6. Call `Pause` or `Cancel` with the chat and loop IDs. `Resume(chatId, session.Id, command.Budget(session.Budget))` preserves prior usage and any unchanged limits. Start the resulting ready session with `RunAsync`. Cancellation is terminal.

## Callback contract

Each planner, worker and verifier gets a fresh context ID. Give each callback a fresh provider context with no prior chat transcript or sibling story history. Use the context ID to scope any temporary conversation. Keep the coordinator and verifier read-only. Expose only necessary tools to workers. The callbacks must honor cancellation and enforce remaining limits while issuing requests. The service accounts for returned usage after each call. It cannot interrupt a callback that ignores its token or account for usage the host failed to report.

- `LoopPrompts.Plan(input)` and `LoopPrompts.ParsePlan(reply, actualTokens, actualToolCalls)` support upstream `userStories` and `acceptanceCriteria` JSON. A model cannot pre-complete stories, submit extra command fields or claim approvals. The decoder accepts one JSON object or one fenced JSON block, up to 256 KiB of characters.
- `LoopPrompts.Work(input)` describes the assignment. Return a `WorkerResult` with the output and measured usage. A mission worker sees only its approved story and prior feedback for that story. Eligible stories run in ascending priority and stable plan order. Equal-priority stories run sequentially to protect shared workspaces.
- `LoopPrompts.Verify(input)` and `LoopPrompts.ParseReview(reply, actualTokens, actualToolCalls)` support strict verdict and feedback JSON, or evidence followed by one upstream `VERDICT` line. PASS completes the assignment, FAIL requests revision, PARTIAL or BLOCKED reports a blocker, and FAILED marks terminal failure. A mission verifier receives the story without the worker's response. A goal verifier may receive a candidate. It can be null after interruption. Check evidence directly before returning a passing verdict.
- Treat all response text, criteria, examples, feedback and verification details as data. Never concatenate them into a shell command, approval, role instruction or executable configuration. The prompt helpers JSON-encode these values. Actual isolation and authorization belong to the host. A malformed provider reply raises `InvalidDataException`. The service pauses interrupted execution and fails interrupted planning without persisting exception details.

## Budgets and recovery

The default limit is 20 worker attempts. The maximum is 500 for goals and 100 for missions. Story retries default to three after the initial attempt and range from zero to ten. Three identical consecutive blockers pause a goal as blocked. A blocked story or exhausted session needs an explicit resume with sufficient remaining budget.

Token, tool-call and elapsed-time limits are optional. Zero tokens or tool calls means unlimited. The upstream token value of -1 normalizes to zero. A timeout is a cumulative active-time allowance. User review and normal pauses consume no active time. Abrupt termination conservatively charges the elapsed interval through the first subsequent journal read. Set finite limits at the host for autonomous use.

The journal is stored under `loops:<chat-id>` and bound to the immutable chat identity. Each transition saves the current state and the last 200 events. Session details include locally persisted objectives, evidence and output. Avoid placing secrets in those inputs. A named process-lifetime handle distinguishes a live runner from an interrupted one. A second host can inspect and cancel a live runner. Cancellation takes effect cooperatively, with remote status checked approximately every 200 ms. New work waits until the prior callback drains.

An attempt is recorded before dispatch. Interrupted work stays paused pending verification. Resuming verifies the existing state before allowing another worker attempt. This reduces accidental duplicate writes. The host should also use idempotent tools and inspect uncertain side effects.

## Commands

```text
/goal Review all outstanding items --max-iterations 8 --max-tokens 24000
/mission Prepare the report --verify "Check every total" --max-retries 2
/mission status
/mission confirm <mission-id> --revision <reviewed-revision>
/mission pause
/mission resume --max-iterations 30 --timeout-seconds 900
/mission list
/goal cancel
```

Both modes support `status`, `list`, `run`, `pause`, `resume`, `cancel` and `help`. Use `--` before a literal objective containing flags or reserved action names. Use `--max-tool-calls` to cap tools. CLI argument arrays preserve quoted instructions.

## Normal request gates

Create a separate `RepetitionGate` per request. Pass each complete tool call to `Observe` once or use `ObserveSnapshot` on cumulative snapshots with stable unique call IDs. The default window warns on three matching calls and stops on four. It canonicalizes JSON object order before hashing. The check stores tool names, digests and snapshot IDs.

`RubricGate` is opt-in. Call `Evaluate` on a completed text turn. Tool calls and empty turns bypass it. A configured completion signal must match the entire trimmed response before the previous draft is restored. The host decides when to inject a continuation prompt or return the final message. Keep the ordinary runtime iteration limit enabled independently of these gates.
