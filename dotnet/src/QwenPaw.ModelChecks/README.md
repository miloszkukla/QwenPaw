# Explicit model checks

`QwenPaw.ModelChecks` runs small, isolated diagnostics through an existing `QwenPaw.Core.IAgentLoop`. Construction, report lookup and `Matches` are passive. Only call `CheckAsync` when the user requests validation of the selected profile. Explain that checks can send synthetic requests to that provider and use tokens or plan allowances.

## Host integration

```csharp
using QwenPaw.ModelChecks;

var checker = new ModelChecker(modelRouter, agentId);
var report = await checker.CheckAsync(profile, ModelProbe.All, timeoutSeconds: 60,
    progress: ShowObservation, cancellationToken: token);

if (report.Matches(currentProfile, currentAgentId))
{
    var status = report.Availability.Status;
    var vision = report.StatusOf(ModelProbe.Image);
    // Display the snapshot or serialize it to the host's scoped settings store.
}
```

Use the same agent ID for the check and lookup. Unscoped callers can omit it from both. The checker forwards this value in `TurnRequest.AgentId` for account routing. Use the model router directly, with no autonomous tools, workspace access, instruction injection, chat persistence or fallback. A transport that reports `ActiveProvider` must map internal clients back to the requested route. A different provider, endpoint, model, protocol or credential variable ends the check without attributing that turn to the original profile.

Select one or more flags. `Text` runs first even if only an optional probe is selected. The default call performs text validation alone. `ModelProbe.All` retains its original value of 15 and selects the four existing probes. Use `ModelProbe.All | ModelProbe.Video` for all five sequential checks. The checker never calls model listing or schedules retries. Individual transports can retry transient requests according to their own policy.

| Probe | Synthetic request | Positive evidence |
| --- | --- | --- |
| `Text` | One short user message asking for OK | Nonempty assistant text. Exact phrasing is unimportant for basic availability. |
| `Tools` | One in-memory diagnostic definition | One call of `qwenpaw_probe` with exactly the expected argument. |
| `Image` | The [upstream 32 × 32 PNG](../../../src/qwenpaw/providers/multimodal_prober.py) and a neutral color question | A red-family color name or its Chinese equivalent. Reasoning and status text are ignored. |
| `Structured` | One prompt requesting a fixed JSON object | A single object with string `code` equal to `PAW_42` and integer `count` equal to 2. Duplicate or extra properties, fences and surrounding prose fail the check. |
| `Video` | The [upstream silent MP4](../../../src/qwenpaw/providers/multimodal_prober.py) and a neutral color question | A blue-family color name or its Chinese equivalent in the visible assistant answer. |

Each request has a single synthetic user message. The checker sends no history, attachments from disk, custom stop strings, generation sampling overrides or extra tools. It keeps the chosen route, reasoning effort and service tier and asks for at most 256 output tokens. A host transport such as an external CLI may enforce its own output policy. The checker bounds consumption at 2,048 events and 65,536 text units per probe, including reasoning and status events.

## Optional video check

Use the passive `ModelChecker.CanSendVideo(profile)` to decide whether to offer the check. Only the native Gemini adapter currently sends `video/mp4` as inline bytes. A custom loop must preserve that attachment. The adapter check cannot determine whether a specific model understands the clip.

```csharp
if (ModelChecker.CanSendVideo(profile))
{
    var report = await checker.CheckAsync(profile, ModelProbe.Video, cancellationToken: token);
    var video = report.StatusOf(ModelProbe.Video);
}
```

`Video` has value 16. Selecting it alone runs text and then video. The probe is independent of the image result. The 1,837-byte H.264 file contains ten 64 × 64 solid-blue frames over one second with no audio. The checker embeds the clip directly and never contacts a media host. It accepts a single blue-family answer, ignoring case and terminal punctuation. Status events, reasoning, ambiguous phrases and arbitrary nonempty replies cannot establish support. This tests a simple visual property and gives no evidence about motion or audio recognition.

After a healthy baseline, an adapter lacking MP4 support yields `Unsupported` with no video call or usage. A failed baseline skips the check with `Unknown`. Older reports remain valid with the same profile fingerprint and return `Unknown` for unmeasured video. New reports may include a fifth observation. Caller cancellation interrupts the check through the same token as the other probes.

## Tool receipt contract

The only offered tool accepts `{"code":"PAW_42"}`. The two-step allowance lets the native loops expose the assistant call before their step-limit guard. The reader stops at the assistant's first batch of tool calls, so those loops never dispatch a tool or request a follow-up turn. A loop that asks its callback first receives an in-memory `Role.Tool` message tied to the call ID.

* One valid request receives `{"received":true,"code":"PAW_42"}`.
* A wrong name, unexpected arguments, duplicate callback or call during a different probe receives `{"received":false}` with `IsError` set.
* A tool name written in ordinary prose, multiple calls or conflicting callback and assistant events provide no evidence of working tool support.

Never connect the probe to a host tool registry. The library provides its own receipt callback and accepts no external executor.

## Interpreting a report

`Availability` describes the text baseline. It follows the [upstream availability categories](../../../src/qwenpaw/providers/provider_model_availability.py) and carries a safe message, HTTP status when exposed by the transport, retryability, UTC check time and verification source. A successful response is marked `live` because it ran through the selected loop. Catalog and provider-only checks are outside this client. An unhealthy text turn skips optional work. A later rate limit, access problem, timeout or transport failure stops further calls without overwriting the earlier text observation.

`Supported` means the probe saw positive evidence. `Unsupported` requires an explicit rejection of the feature or chat API, or a known adapter limitation. A generic HTTP 400, incorrect color, malformed output, empty response, skipped check or unrequested probe returns `Unknown`. Some adapters intentionally suppress provider error bodies. A strict JSON answer demonstrates behavior under a prompt and gives no guarantee of API-level schema enforcement. Image recognition does not test audio or video.

`ElapsedMilliseconds` measures wall-clock duration using a monotonic timer. Optional `FirstOutputMilliseconds` measures time to visible output or a tool call. `Usage` sums reported input, output and cached token counters. Cached tokens are a subset of input. Counters may be absent on one or more probes. Missing, inconsistent or overflowing measurements stay null. `progress` receives each finished or skipped observation. Return promptly and marshal changes to the UI thread.

The timeout is per probe, defaults to 60 seconds and accepts 1–600 seconds. Caller cancellation throws `OperationCanceledException`. A deadline produces an inconclusive observation and stops further probes. A late reply cannot update the report. Hosts must propagate cancellation into model transports, particularly when launching subprocesses. Remote services can still charge for work they accepted before cancellation.

## Freshness and privacy

The JSON-serializable report contains fixed diagnostic messages and measurements. It omits raw prompts, responses, tool arguments, exception text, URLs and credentials. Its versioned fingerprint covers the supplied provider configuration, including endpoint, model, generation settings and credential variable name, plus the agent scope. Display-name edits preserve the fingerprint. The checker never resolves or saves secret values.

Before saving and before displaying a report, compare it with the current profile and agent via `Matches`. Also discard reports on account or credential rotation, profile deletion or changed managed model files behind an unchanged identifier. The host owns account state, persistence, refresh policy and any revision check needed for concurrent edits. A fingerprint is a freshness check and grants no authorization.

The [offline tests](../../tests/QwenPaw.ModelChecks.Tests/) exercise deterministic loop fixtures, a manual clock and the native HTTP loop with an in-memory handler. They issue no live provider requests, run no real tools and use no customer data.
