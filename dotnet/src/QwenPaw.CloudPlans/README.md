# CloudPaw planning

This .NET 11 service ports the bundled [proposal_choice](../../../plugins/bundle/cloudpaw/tools/proposal_choice.py) and [manage_prd](../../../plugins/bundle/cloudpaw/tools/manage_prd.py) workflows. It stores plans, owner choices and product requirements documents (PRDs) in a local QwenPaw profile. It has no cloud client, network transport, command runner or provisioning step. A selection records a preference. It grants no permissions.

## Host contract

Construct `CloudPlanService(PawStore store, TimeProvider? clock = null)` with the host's open profile. The host owns the store and selects an authorized chat. Only an owner-initiated local console chat is eligible. Archived chats are read-only. Remote, scheduled and background sessions have no access.

1. Read `Load(chatId)`. An empty chat has revision zero. Display the revision and the full relevant proposal or PRD before requesting an owner action.
2. Capture the displayed `Revision` with that action. Every mutation takes `chatId`, `expectedRevision`, its operation arguments and an optional cancellation token. It returns a detached `CloudPlan` snapshot. If the revision changed, reload and present the new content for review. Never retry an old decision against a new revision.
3. Use `History(chatId)` for newest-first snapshots or `Load(chatId, revision)` for an exact retained snapshot. A missing revision raises `KeyNotFoundException`.

| Method | Arguments after the revision | Effect |
| --- | --- | --- |
| `Compare` | `dataJson, strategyNamesJson?` | Publish a fresh comparison with a unique ID and a one-hour deadline. |
| `Choose` | `comparisonId, proposalNumber, notes?` | Record the owner's one-based choice for this pending comparison. |
| `RequestChanges` | `comparisonId, feedback` | Close the comparison with the owner's feedback. |
| `Decline` | `comparisonId, reason?` | Close without a selection. |
| `ManagePrd` | `argumentsJson` | Create or edit a draft using the operations below. |
| `Review` | `notes?` | Record an explicit owner review of the current nonempty PRD. |
| `MarkPassed` | `storyIds` | Record the owner's findings for selected stories of a reviewed PRD. |

Use the five owner actions only from explicit owner controls. A deadline reached without a choice produces `Expired` with no selection. Cancellation, an empty reply and a disconnected client never select a proposal. A closed comparison needs a fresh `Compare` call to reopen discussion.

## Model tools

`CloudPlanService.Tools` exposes two draft tools. Both require host approval. Bind them only for a selected owner chat. Capture the plan revision when showing the exact call for approval, then pass that same revision, call ID and arguments to the service.

```csharp
// After the host approves this exact draft edit at the displayed revision.
ChatMessage receipt = await plans.ExecuteDraftAsync(
    chatId, displayedRevision, approvedCall, cancellationToken);
```

Success returns a short JSON receipt with a revision, counts, `stop=true` and either `pending_owner_choice` or `pending_owner_review`. Present the saved data to the owner and stop for their response. An invalid or stale tool call returns an error message. Cancellation propagates. No model tool can choose a proposal, review a PRD or call `mark_passed`. Keep chat IDs, review state and file paths out of model arguments.

### Proposal input

Supply a JSON array of rows or a nested array of one to five tables. Every row has ten cells in the upstream order.

| 资源类型 | 资源用途 | 规格 | 地域 | 数量 | 计费方式 | 时长 | 原价 | 优惠 | 预估算费用 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Type | Purpose | Specification | Region | Quantity | Billing | Duration | Original price | Discount | Estimated cost |

Cells are strings or objects with `text` and an optional HTTPS `url`. Render them as untrusted display data. The service never follows links or calculates prices. The optional final `合计`, `总计` or `Total` row supplies `EstimatedCost`. An absent total remains unknown. The parser removes headers, accepts flat groups separated by total rows and uses matching strategy names to group regular flat tables. Prefer explicit nested tables for unequal lengths. Malformed rows fail the whole operation.

The model tool accepts `data` and optional `strategy_names` as JSON-encoded strings or arrays. A table holds up to 64 rows. A cell holds up to 512 characters, a reference up to 2,048 and a strategy name up to 80.

### PRD input

```json
{
  "operation": "create",
  "project": "Private Cloud",
  "description": "Review ownership and recovery requirements",
  "stories": [
    {
      "id": "US-001",
      "title": "Describe ownership",
      "description": "Identify the owner of the proposed resources.",
      "acceptanceCriteria": ["The owner is named in the design."],
      "priority": 1
    }
  ]
}
```

`create` requires a project, description and one to 64 stories. Optional `branch_name` defaults to a `mission/` label derived from the project. It is display metadata. No branch or directory is created. Stories use unique IDs from `US-001` to `US-999`, positive integer priorities and one to 24 nonempty acceptance criteria. New stories start with `passes=false` and optional notes.

- `add` takes one `story`.
- `update` takes `story_id` and `fields`. Only title, description, acceptanceCriteria, priority and notes are editable. Updating a story clears its previous pass.
- `delete` takes distinct existing `story_ids`. An empty document can be rebuilt with `add` and cannot be reviewed or complete.

Structured fields also accept JSON-encoded strings. Bulk operations reject unknown targets atomically. The document's `PrdRevision` changes after each content edit. `ReviewedRevision` records the most recently reviewed document. Use `IsReviewed` to check the current document. Progress and proposal decisions change the overall revision independently. They do not review a new document.

## Storage and verification

Each chat has one `cloud-plan:<chatId>` setting bound to its chat, storage, session, agent and creation identity. The host removes that key on clear or deletion. One SQLite compare-and-swap persists the new snapshot and its history together. A request and a current snapshot each have a 192 KiB UTF-8 limit. The journal keeps at most 24 snapshots within 1 MiB. Older snapshots leave the journal first. Invalid stored data fails closed.

From the `dotnet` directory, run the disposable offline test suite with `dotnet test tests/QwenPaw.CloudPlans.Tests -c Release`.
