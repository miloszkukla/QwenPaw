# QwenPaw.Decisions

This .NET 11 library implements the [local Piccolo protocol](../../../plugins/provider/local-llamacpp/PICCOLO.md), [tool risk review](../../../src/qwenpaw/security/decision_model.py) and [recoverable context compaction](../../../src/qwenpaw/agents/context/decision_compaction.py). It depends only on QwenPaw.Core. Both features default to disabled. The library never starts a process, downloads a model, opens host files, modifies history or executes tools.

## Configure a separate local service

Use a trusted, explicitly selected Piccolo decision service. The [upstream server patch](../../../scripts/patches/piccolo-llama.cpp.patch) supports the model's special attention and candidate scoring. A running Flash chat server alone does not provide Piccolo decisions. Choose a separate port, configure the exact server model alias and verify that the server reports `decisions` in its output modalities. The client never switches to a chat model or a cloud provider.

```csharp
using QwenPaw.Core;
using QwenPaw.Decisions;

var options = new DecisionOptions(
    Model: "agentscope-ai/Piccolo-4B-Q4_K_M",
    BaseUrl: "http://127.0.0.1:8181/v1",
    KeyVariable: "PAW_PICCOLO_KEY",
    ReviewEnabled: true,
    CompactionEnabled: true).Validate();

using var decisions = new DecisionClient(options);
```

- The HTTP transport accepts HTTP or HTTPS on `127.0.0.1`, `[::1]` or `localhost` with an optional port and root, `/v1` or `/v1/systemone` path. It normalizes `localhost` to `127.0.0.1` to avoid name resolution. Use a matching certificate for HTTPS.
- `KeyVariable` names a host environment variable resolved per request. A missing named credential prevents dispatch. Omitting the variable uses the upstream placeholder `Bearer local`. Prefer an authenticated endpoint owned by the host. A loopback address alone cannot establish the identity of another local process.
- The built-in transport posts uncompressed JSON with `model`, `state` and `questions` to `/v1/systemone`. It disables redirects, proxies, cookies and decompression. Each request is capped at 128 KiB and each JSON response at 64 KiB. Only a 200 response with the configured model, all expected answers and valid integer token usage is accepted.
- Alternatively use `new DecisionClient(options, SendAsync)` with a trusted `Task<byte[]> SendAsync(ReadOnlyMemory<byte> request, CancellationToken token)` callback. The callback receives the UTF-8 request and returns the raw UTF-8 JSON response. It owns transport, authentication and response buffering. Supply options with no URL or credential for this path.
- Reuse one client per single-slot service. Calls serialize across both features. Waiting for the slot counts toward the deadline. The default deadlines are seven seconds for review and 30 seconds for compaction. Caller cancellation propagates. A callback ignoring cancellation can keep the slot occupied, while subsequent calls still time out safely. Dispose the client on shutdown.

## Review a tool

Run deterministic policy checks first. Preserve existing denials. Only call the reviewer on operations the host selects for review. The return value is advisory and can add an approval requirement. It never grants permission. Keep the existing approval UI and enforce the decision on the exact call before dispatch.

```csharp
ToolReview review = await decisions.ReviewAsync(call, requiresApproval, cancellationToken,
    operation: "write", sandboxed: isSandboxed);
requiresApproval |= review.RequiresApproval;
```

The `tool-risk-v6` request includes the tool, operation, a screened target, parameter names, sandbox flag and baseline approval flag. Only known file, directory, skill, simple command and URL-origin fields can supply an inferred target. A host may pass a screened `target` explicitly. Arbitrary argument payloads, file contents, free-form scripts and conversation history stay out of review requests. Broad, sensitive, conflicting, unsupported or malformed targets require confirmation without contacting the model. The conservative command filter supports simple file operations and omits compound commands. The client performs no Python source evaluation or filesystem inspection.

Piccolo returns a four-way impact choice and three `noul` probabilities for destructive effects, secret exposure and permission changes. A low-risk result requires `read_only` or `routine`, both confidence and selected probability at least 0.8, and each individual risk at most 0.10. An existing approval requirement raises these thresholds to 0.95 and 0.02 and remains in force. Nonfinite, out-of-range, missing or duplicate values, inconsistent probability distributions and unexpected labels invalidate the response. A disabled reviewer preserves the original flag. With review enabled, uncertainty or failure requires confirmation.

## Select recoverable previews

Map only authorized, fully archived tool call IDs to durable recovery strings for the current agent and chat. The client treats keys as case-sensitive. Supply these references only after saving the full original outputs. Keep the originals in the host archive.

```csharp
DecisionSelection selection = await decisions.SelectAsync(history, sourceReferences, cancellationToken);
foreach (DecisionPreview proposal in selection.Previews)
{
    // Match CallId, MessageId and SourceReference to the still-current host snapshot.
    // Replace only the projected tool text, only if the real formatted token count falls.
}
```

The first message, active user turn, six most recent messages by default, failed or partial work, attachments, tagged messages and already folded results are protected. A candidate needs exactly one ordered call and matching successful result, valid argument JSON and a durable pointer. The client snapshots mutable tool arrays before queuing. It checks for stale history and references before each request and before returning. The host must recheck under its own commit lock, preserve all message identities and tool pairs, and keep deterministic Scroll budgeting, recovery and eviction active. Mark applied projections with `ContextTag = "decision_compacted"` or omit their references from later selections.

To rehydrate an approved projection, keep the approved limit and call `DecisionClient.Preview(originalText, limit, sourceReference)` with the original durable text and current pointer. The helper accepts limits from zero through 16,000 UTF-16 code units and a nonblank single-line pointer of up to 1,024 characters. It preserves surrogate pairs and appends the pointer even if the original text would be shorter. Apply it only to previously selected results.

Requests include bounded visible task text, tool names, argument names with values withheld and eligible result excerpts. System prompts, reasoning, attachments, signatures, raw argument values and recovery pointers are excluded. Credential screening is conservative and cannot identify every secret in free text or echoed output. The host must limit the supplied context and references to material the selected process may see.

The local batching limits follow [ReMe](https://pypi.org/project/reme-ai/0.4.2.0/) with a 1,600-token state estimate, 4,096-token request estimate, one active batch and 80% of the compaction deadline reserved for scoring. Oversized evidence stays intact. The client considers up to 128 eligible pairs in a snapshot of at most 8,192 messages. Default evidence and preview limits are 2,000 and 300 characters. Only results at or below the 0.1 keep-probability threshold can produce a shorter preview. Each preview uses the original text's ends and the host-provided recovery pointer. The model supplies probabilities only.

Any failed batch discards the entire proposal. Disabled, unavailable, timed-out, malformed, stale and empty selections leave the host free to continue normal Scroll processing. `Status` reports the outcome and `Usage` preserves validated token counts where available. Neither transport exceptions nor raw server diagnostics appear in review reasons.

## Verification

Run `dotnet test tests/QwenPaw.Decisions.Tests -c Release` from the `dotnet` directory. The suite uses synthetic callbacks and disposable loopback HTTP listeners. It covers typed protocol validation, approval preservation, privacy filters, batching, stale snapshots, cancellation, bounded reads, credentials and redirect refusal. These checks do not measure Piccolo's prediction quality or exercise a real checkpoint.
