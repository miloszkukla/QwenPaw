# Local desktop management API

`qwenpaw serve [port]` builds the HTTP server with `QwenPaw.ManagementApi.DesktopApi.Build(host, token, port)`. It uses `QWENPAW_API_TOKEN`, defaults to port 8088 and starts the profile scheduler. Embedders own the `PawHost` and can start the scheduler separately. The limited Hub continues to use [PawApi](../QwenPaw.Api/README.md) directly. Building either server alone starts no schedules, model calls or proactive suggestions.

The server binds to IPv4 loopback. Use the existing bearer token over the same local origin. Every additional route requires authentication. The bearer is a local owner credential. Keep it private. Agent selection scopes each operation within the shared profile.

Use the prefix `/api/agents/{agentId}` before each path below. The shorter `/api` prefix accepts `X-Agent-Id` or `agent_id` and otherwise selects the active agent. Conflicting selectors fail. Send one JSON object per mutation, up to 256 KiB. Duplicate keys, unsupported fields and mismatched resource owners are rejected. Use `"confirm": true` only after the user has reviewed the exact operation.

## Profile clock

Use `GET /api/config/user-timezone` for the effective time zone and `system` flag. `PUT /api/config/user-timezone` accepts `{"timezone":"Europe/Warsaw"}` or `{"system":true}`. This setting applies to every agent. Omit agent selectors. It changes clock readings and defaults for new schedules. Existing jobs and heartbeat rules keep their saved time zones.

## Scheduling and heartbeat

| Method and path | Behavior |
| --- | --- |
| GET `/cron/dispatch-targets` | Lists local console delivery. |
| GET or POST `/cron/jobs` | List or create this agent’s jobs. New jobs default to paused. Enabling requires confirmation. |
| GET, PUT or DELETE `/cron/jobs/{id}` | Read specification and state. Replacing and deleting require confirmation. |
| GET `/cron/jobs/{id}/state` or `/history` | Read scheduler state and execution records. Raw exception details stay local. |
| POST `/cron/jobs/{id}/pause`, `/resume` or `/run` | Pause, resume or run once. Resume and manual runs require confirmation. Manual runs wait for the scheduler callback. |
| GET or PUT `/config/heartbeat` | Read or update the heartbeat interval, time zone, active hours and timeout. Enabling requires confirmation. |
| POST `/config/heartbeat/run` | Check the local heartbeat now with confirmation. |

This example creates a paused job. Review the saved prompt before enabling it.

```json
{
  "name": "Weekly report",
  "schedule": { "type": "cron", "cron": "0 9 * * mon", "timezone": "UTC" },
  "request": { "input": "Draft the weekly report." },
  "enabled": false
}
```

One-time schedules use `"type": "once"`, an ISO `run_at`, optional `repeat_every_days` and either `repeat_until` or `repeat_count`. An explicit offset identifies an instant. Wall times use the named time zone and must be unambiguous. Jobs are local agent prompts with inbox results. The `request.input` field accepts a string or an upstream array of user messages containing text blocks. The API joins text with newlines and rejects other roles, file URLs, external delivery and requests to disable tool safeguards. Keep secrets out of user-authored prompts and titles. Obvious credential patterns are filtered, but ordinary text may contain private information.

Heartbeat accepts upstream `activeHours` and `timeoutSeconds` as well as their snake case forms. Use `every` such as `2h30m`, `target` of `main` or `inbox`, and an optional `activeHours` object containing `start` and `end` in 24-hour HH:mm format. The API cannot enable or manually run an external heartbeat.

## Checkpoints

All checkpoint paths are relative to `/workspace/checkpoints`. The host provides a fixed workspace and snapshot directory for the selected agent. The API accepts no external roots.

1. Use GET `/status` and GET `/graph?limit=100` to see the current timeline. A response contains at most 200 entries. POST `/snapshot` with a name and optional local `chat_id` or `session_id` to save a snapshot.
2. POST `/restore/preview` with the selected `commit`. Review the returned paths and actions. POST `/restore` with that commit, the returned `preview_token`, an explicit `files` array and confirmation. A selection that deletes newly added files also requires `"allow_deletes": true`. The service checks for changes again under its workspace lock and creates a recovery checkpoint.
3. POST `/reopen` with a commit and confirmation to fork a conversation at its saved anchor. File restore and conversation reopening are separate operations.
4. PATCH `/auto` sets `enabled` and optional `debounce_seconds`. Enabling requires confirmation. GET or PATCH `/gc/settings` reads or changes retention. Changes require confirmation.
5. POST `/gc/preview` with optional `compact` and inspect the removal list. Apply with POST `/gc` using the same options, the preview token and confirmation. For a full reset, POST `/reset/preview` and then DELETE the checkpoint root with the returned token and confirmation in the request body.

## Conversation controls

- GET or PATCH `/config/scroll` reads or updates native Scroll options. PUT is also accepted. `prune_tool_results` switches ordinary previews on or off. `tool_preview_bytes` and `recall_page_bytes` set separate UTF-8 byte limits. `summary_provider_id` must identify a configured provider or be null. The endpoint cannot grant cross-agent recall or history queries. Set `history_retention_days` to a positive integer up to 36500 to limit Scroll recall. Only the desktop or CLI can extend a limit or reset it to zero for unlimited recall. The base API continues to serve per-chat context, recall and compaction.
- GET or PUT `/chats/{id}/proactive` reads or changes per-chat opt-in. Specify `enabled`, optional `idle_minutes` and confirmation when enabling. POST `/chats/{id}/proactive/cancel` with confirmation suppresses a pending attempt. These endpoints never invoke the generator directly.
- GET or POST `/advisor-mode` reads or partially updates settings. Changes involving an enabled Advisor require confirmation. Each model override is a configured `provider_id` and `model` pair. An explicit null clears an override. GET `/advisor-mode/session?chat_id={id}` reports session state and usage. POST `/advisor-mode/session/start` or `/advisor-mode/session/exit` with `chat_id` and confirmation controls the active session. Private transcripts and provider credentials are omitted.
- GET `/chats/{id}/loops` lists goals and missions. Filter with `mode=goal` or `mode=mission`. GET `/chats/{id}/loops/{loopId}` includes reviewable stories, budget, progress and revision.
- POST `/chats/{id}/loops` takes `mode`, `objective` and confirmation. Optional limits include `max_iterations`, `max_tokens`, `max_tool_calls` and `timeout_seconds`. Missions also accept `max_retries_per_story` and textual `verification_instructions`. A mission first generates a plan for review.
- POST `/chats/{id}/loops/{loopId}/{action}` with confirmation to `pause`, `cancel`, `run`, `resume` or `confirm`. Confirming a mission requires its exact reviewed `revision`. Resume accepts updated limits. Use the returned `run_id` with the shared run and event endpoints.

Use local console chats with `user_id` set to `local` for these controls. Ordinary message text is literal, including slash commands. A workflow tool request still requires its own exact approval. Use the child chat, session, run and request IDs from `/approval/list`. Loop confirmation never approves a tool call.

## Foreground tool calls

GET `/tool-calls` lists this agent’s active, offload-eligible calls in this host. GET `/tool-calls/{chatId}` or the query `chat_id` selects a local console chat. The optional `limit` ranges from 1 to 100 and defaults to 100. The response includes `items`, the returned `count` and the matching `total` before applying the limit. Each item carries `agent_id`, `chat_id`, `run_id`, a host-generated `tool_call_id`, `tool_name`, `status`, `elapsed` and `offload_remaining` in seconds. A null countdown means no automatic move is pending. Arguments, provider call IDs and output stay out of this view.

After checking `can_keep`, `can_move` or `can_cancel`, POST `/tool-calls/{chatId}/{tool_call_id}/{action}` with the exact IDs from the snapshot and a confirmed JSON body such as `{"run_id":"observed-run-id","confirm":true}`.

| Action | Effect |
| --- | --- |
| `keep` | Suppress automatic offload for this call. A later manual move remains possible. |
| `move` or `offload` | Request transfer of the running operation to a background task. Use task controls after transfer. |
| `cancel` | Request cooperative cancellation of the tool alone. The chat continues. |

HTTP 202 acknowledges the request. Refresh after a 409 conflict. A call may finish during a move or complete despite cancellation. No action extends a transport timeout, reverses side effects or replays the operation. See [foreground call behavior](../QwenPaw.Inbox/README.md#foreground-calls) for the native host contract.

Run `dotnet test tests/QwenPaw.ManagementApi.Tests -c Release` from the dotnet directory. Tests use real loopback listeners, temporary profiles and an offline model.
