# Local HTTP API

Set `QWENPAW_API_TOKEN` to a private token and run `dotnet run --project src/QwenPaw.Cli -- serve 8088` from the dotnet directory. Use the same token in your client. A configured chat provider is required for model calls.

`PawApi.Build(store, runtime, workspace, token, port, tasks)` creates an ASP.NET Core application. Start and dispose it in the host. It binds to `127.0.0.1` on port 8088 by default. Port 0 lets Kestrel select a free port. Pass the host's shared `BackgroundTasks` to enable the task and inbox routes.

The full desktop host can add [management routes](../QwenPaw.ManagementApi/README.md) with `DesktopApi.Build(host, token, port)`. These cover schedules, heartbeat, Scroll settings, checkpoints, proactive suggestions, Advisor and workflow controls. The limited Hub uses the base API.

GET `/api/healthz` and GET `/api/health` are public. All other requests need an `Authorization: Bearer <token>` header. Use a high-entropy private token. The listener checks the local address, Host, port and browser origin. A token grants access to the entire local profile, including file downloads, user decisions and configured providers. Do not expose this listener through a public reverse proxy.

Requests and responses use snake_case JSON. Conversation, workspace, approval, usage and task routes also work under `/api/agents/{agentId}`. Select the current agent with the path, the `agent_id` query parameter or the `X-Agent-Id` header. The active profile is the default. Unscoped token totals include all agents.

## Send a message

```sh
curl -N http://127.0.0.1:8088/api/console/chat \
  -H "Authorization: Bearer $QWENPAW_API_TOKEN" \
  -H "Content-Type: application/json" \
  -d '{"session_id":"demo","user_id":"local","prompt":"Describe this workspace."}'
```

The response carries `X-QwenPaw-Chat-Id` and `X-QwenPaw-Run-Id`. Each server-sent event holds a JSON content delta, saved message, approval request, replay marker or final response. A disconnected subscriber leaves the run active. POST again with `reconnect`, `expected_chat_id` and `expected_run_id` for the live run, or GET `/api/runs/{id}/events` for a stored replay. Use the run ID for cancellation to avoid stopping a successor.

## Route groups

| Prefix under `/api` | Operations |
| --- | --- |
| `agents`, `models` | List and edit native agents, inspect configured models, select an active model. Configure credentials, remote URLs and shell access in the host. |
| `chats` | Create, resolve, search, update, archive, fork, delete, choose a model, read status, page messages, retrieve user prompts and start or list runs. |
| `chats/{id}/reasoning` | GET the selected model, saved and effective effort and options. PUT exactly `provider_id`, `model` and `effort` on an idle conversation. A null effort restores this model’s default. |
| `chats/{id}/context`, `recall`, `compact` | Inspect Scroll context with a numeric `usage` breakdown of retained tokens, recall history in the selected agent and summarize a conversation. History retains raw Scroll markers. Displayed replies omit them. |
| `console/chat`, `runs`, `approval` | Send text or inline base64 files, reconnect, inspect runs, stop generation, list approvals and approve or deny one exact request. |
| `workspace`, `skills`, `tools` | Browse the guarded file tree, read UTF-8 byte ranges, download files, use If-Match for edits, edit Markdown and memory, search notes, review skills and toggle tools. New and changed skills require a separate enable action. |
| `token-usage` | Query UTC daily and provider/model totals and details. A call represents a usage slice or an older run with aggregate usage. |
| `agent-stats` | GET one agent’s [messages, channel activity and usage](../QwenPaw.Storage/AgentStats.md) for inclusive UTC dates. Optional `start_date` and `end_date` use YYYY-MM-DD with a maximum span of 365 days. |
| `agent-stats/llm-tool-trend` | GET the owner’s combined daily model and tool counts across this profile. Use the unscoped route without agent selectors. |
| `console/chat/task`, `console/chat/tasks` | Submit a background task, retry with a client request ID, list, wait, watch state events, cancel and download a result artifact. |
| `console/inbox`, `console/push-messages`, `messages/send` | Query events, inspect traces and pending decisions, mark read, delete, poll notices and deliver local console messages. |

This is a native subset of the Python console protocol. The API does not expose remote skill installation, arbitrary filesystem roots, provider secrets, remote channel dispatch, community accounts or a browser frontend.

Run `dotnet test tests/QwenPaw.Api.Tests -c Release` from the dotnet directory. Tests use disposable profiles, a scripted model and real loopback sockets.
