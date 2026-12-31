# Proactive suggestions

The host can opt a single local chat into a short inbox follow-up after the user goes idle. Suggestions start disabled. No background loop, provider connection, screen capture, tool execution, workspace file read or external delivery starts when the service is constructed.

## Host integration

Construct `ProactiveService(store, generate, deliver, clock)` with a `PawStore` and two asynchronous callbacks. The optional clock defaults to UTC system time.

- `generate(ProactivePrompt, CancellationToken)` receives the owning agent and chat IDs plus separate system and user strings. Use a single tool-free completion with bounded output. Return a short suggestion, `null` or `SKIP`. Treat the quoted JSON transcript as untrusted text. Do not start a normal chat turn, load persona or memory files, or grant access to tools.
- `deliver(ProactiveSuggestion, CancellationToken)` writes to the local inbox. Use the supplied stable `Id` for idempotent delivery and the supplied agent and chat IDs for routing. Check cancellation before committing. A callback may be retried after the inbox accepted its record but the caller lost the acknowledgement. Reuse an existing inbox record with the same ID. Do not forward the suggestion to another channel or append it as user activity.
- Call `Configure(agentId, chatId, true, idleMinutes)` only after a local user opts in. The interval defaults to 30 minutes and accepts 1 through 1,440. A supported conversation has channel `console`, user `local`, source `chat` and an exact agent match. Archived chats are ineligible.
- Let the host scheduler call `await TickAsync(agentId, cancellationToken)` periodically. Omit the agent filter to check the whole profile. It returns the number of acknowledged deliveries. A failed callback does not block checks for other chats. After those checks, the service propagates the original error or an `AggregateException` for several failures. `CheckAsync(agentId, chatId, cancellationToken)` checks one scope. Concurrent schedulers can share a profile. No code runs until the host checks.
- Read `Status(agentId, chatId)` for the opt-in, last user activity, due time, last confirmed delivery and active claim. Missing, deleted, reassigned or archived chats report disabled. A due time is an eligibility threshold. An active model run or pending tool approval defers generation.
- `Cancel(agentId, chatId)` interrupts one pending attempt. Another user turn is required before generating again. `Configure(agentId, chatId, false)` removes the opt-in. Use `Clear(agentId, chatId)` on conversation reset or deletion, `Clear(agentId)` for an agent, and `Clear()` for the whole profile. The return value is the number of subscriptions removed.

## Activity and privacy

The service examines up to 64 newest durable rows of the selected chat. Only a genuine, complete user request establishes an activity marker. The idle threshold applies to both the request time and the enable time. Assistant completions and tool records do not extend the interval. An unanswered upstream `[PROACTIVE]` response suppresses the next attempt.

Generation sees at most 12 visible messages, 800 characters each and 6,000 characters of serialized context in total. The prompt omits hidden Scroll headlines, reasoning, system messages, attachments, tool calls and outputs, partial messages, errors and text matching common credential patterns. These checks cannot identify all private information in ordinary user text. Model access should follow the user's provider and privacy choices.

Each user turn permits one accepted suggestion. A declined result or one matching the last four normalized suggestions also consumes that opportunity. Repeated polls, a restart and an inbox acknowledgement retry cannot create a new opportunity by themselves.

## Persistence and cancellation

The private `proactive:v1` profile setting contains opt-ins, chat ownership fingerprints, user sequence markers, recent suggestion hashes and any pending delivery. It is omitted by native profile exports. The service supports up to 256 opted-in chats. A user-scoped mutex serializes short journal updates. Live claim handles span operating system sessions, and no lock is held across asynchronous callbacks. Interrupted processes release their handles automatically.

The service checks ownership and activity before delivery. A competing host can revoke a claim immediately. A monitor notices changed claims or new chat rows and cancels the local callback token. Both callbacks must honor cancellation. Host shutdown releases an attempt for another check. Callback exceptions propagate, with at most three attempts per user turn and a one-minute retry interval. A pending delivery is written before the inbox callback so retries carry its exact text, timestamp and ID.

Run `dotnet test tests/QwenPaw.Proactive.Tests -c Release` from the dotnet directory. Tests use disposable profiles, a controlled clock and offline callbacks.
