# Visual Compact

Optional .NET 11 request-time compression for a verified image-capable model. It runs after Scroll prepares a provider's request. The original conversation, Scroll state and stored tool messages remain intact.

## Host API

Keep one `VisualCompactService` per trusted host account. A probe contacts the chosen model through the supplied callback or agent loop, so offer it as an explicit user action. Normal preparation never sends a probe or invokes a model. Enablement defaults to off.

```csharp
var visual = new VisualCompactService();

// Run only on an explicit capability check.
bool accepted = await visual.ProbeAsync(provider, agentLoop, cancellationToken);

// Prepare each outbound request, after Scroll and provider selection.
var options = new VisualCompactOptions(Enabled: accepted, Effort: VisualEffort.Medium);
var result = await visual.PrepareAsync(provider, nativeMessages, options, cancellationToken);
var outgoing = result.Messages;
var receipt = result.Receipt;
```

- Send `outgoing` only for this provider request. Keep `nativeMessages` for conversation storage, retries and later turns. Prepare again for each fallback provider using its original native input.
- Pass `MediaStripped: true` if the provider formatter drops images. Pass `ContextMessageIds` with the canonical history IDs if a request contains extra untagged synthetic messages.
- `SupportsImages(provider)` reports the latest successful challenge for that exact provider ID, kind, URL, model and key-variable identity. Call `Invalidate(provider)` when credentials or serving behavior change. Challenge results live in memory. An invalidation also defeats delayed responses.
- A successful transform exposes `result.Recall`. For the active request only, bind `VisualRecall.Definition` to `result.Recall.ExecuteAsync` when the name is available. The read-only `recall_context` tool searches the compressed source passages. A host may also call `Find(query, limit)`. Keep this object scoped to its request and chat.
- The receipt reports the decision, original range, complete turns, message and image counts, token costs and savings. A skipped transform returns the original message objects and no recall data.

## Capability and cost

Each challenge creates a random six-character code and renders it into PNG pixels. The answer is absent from the message text, filename and image metadata. The agent-loop overload uses one isolated turn without tools, chat history or fallback. A host with its own transport may instead pass a `Func<ChatMessage, CancellationToken, Task<string>>` that sends the supplied message to the selected provider. Only an exact answer, ignoring case and surrounding whitespace, passes. Probe cancellation propagates.

The text budget uses Scroll's bundled Qwen tokenizer or an injected `ITokenCounter`. The image budget rounds each page up to 28 by 28 pixel patches and adds a 10% margin across all pages. The receipt includes framing and exact-string annotations. These counts estimate request cost. Actual provider billing and image tokenization can differ. The transform keeps native text unless estimated total savings exceed 10%.

## Preservation and rendering

The planner selects one contiguous prefix of complete turns and keeps at least the two most recent real user turns. It preserves system prompts, Scroll banners, original media, synthetic cues, partial messages and protocol-bound thought signatures. Tool results must match their calls. Invalid pairing, unsupported input or an accounting failure leaves the native request intact. Private reasoning is excluded from rendered text, recall and claimed savings.

The three density presets reuse QwenPaw's [frozen bitmap atlases and licenses](../../../src/qwenpaw/agents/context/visual_compression/assets/). The resources are decoded as data. The renderer uses the .NET base class library for PNG encoding and needs no installed fonts, Node, Python or graphics server. It wraps wide glyphs at cell boundaries, escapes unavailable codepoints and colors role labels independently from message contents.

The low, medium and high presets use 8×16, 6×13 and 5×8 cells respectively. The maximum page size is 1568×728. Preparation reserves room for native images within a total of 64 images, caps generated PNG data at 16 MiB and processes up to 524,288 source characters. A larger or unsupported turn stays native. At most two transformations run concurrently.

## Offline validation

Run `dotnet test dotnet/tests/QwenPaw.Visual.Tests -c Release` from the repository root. Tests independently verify PNG framing, checksums and pixel data, solve fresh probes from rendered image pixels, exercise a synthetic agent loop and check pairing, media boundaries, cancellation, recall and the strict savings cutoff. The tests make no model or network requests.
