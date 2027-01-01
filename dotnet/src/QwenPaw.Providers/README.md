# QwenPaw providers

`AgentLoop(HttpClient)` implements `IAgentLoop`. The caller owns the client. Disable cookies and automatic redirects and keep the client's default headers free of credentials. Set `ProviderProfile.KeyVariable` to an environment variable name. Empty names allow anonymous endpoints such as local Ollama. A configured name with no value fails before sending.

```csharp
using QwenPaw.Core;
using QwenPaw.Providers;

using var http = new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false
});
var loop = new AgentLoop(http);
var provider = ProviderCatalog.Presets.Single(p => p.Id == "dashscope");
var turn = new TurnRequest(provider, [new(Role.User, "Hello")], []);

await foreach (var e in loop.RunAsync(turn, (_, _) => throw new InvalidOperationException()))
{
    if (e.Kind == TurnEventKind.Text)
        Console.Write(e.Text);
}
```

## Model selection

`ProviderCatalog.Presets` reads bundled defaults from the [upstream index](../../../src/qwenpaw/providers/data/index.json). `ProviderCatalog.Models(id)` lists offline suggestions. Discovery-only presets may have an empty model until the user chooses one. Live discovery uses `await loop.ListModelsAsync(provider, token)`. Catalog entries do not guarantee availability on an account.

| Kind | Base URL example | Protocol |
| --- | --- | --- |
| OpenAI | `https://dashscope-intl.aliyuncs.com/compatible-mode/v1` | Chat completions, including Qwen and compatible servers |
| Responses | `https://api.openai.com/v1` | Stateless Responses with completed encrypted reasoning items preserved during tool rounds |
| Anthropic | `https://api.anthropic.com` | Messages with API key header |
| Gemini | `https://generativelanguage.googleapis.com` | Streaming GenerateContent with function IDs and signatures |
| Ollama | `http://127.0.0.1:11434` | Native chat, tags, and newline-delimited JSON. An explicit `/v1` selects Chat Completions |

See the protocol references for [OpenAI function calls](https://developers.openai.com/api/docs/guides/function-calling), [Ollama tool calling](https://docs.ollama.com/capabilities/tool-calling), and [Gemini thinking](https://aistudio.google.com/docs/thought-signatures). Codex requests belong to the separate harness. The HTTP loop rejects Codex profiles, including fallbacks.

## Generation settings

The six optional fields at the end of `ProviderProfile` are typed. Existing profiles load with all six unset. Nulls stay out of both the saved profile and outgoing request. Setting an explicit zero for penalties or the seed sends that zero. Use `ProviderGeneration.Capabilities(profile)` to populate a settings form and `ProviderGeneration.Validate(profile)` before saving. Validation returns the profile or throws `ArgumentException`. Each HTTP round checks the settings again and reports a safe `ProviderException` before dispatch if they are invalid.

```csharp
var profile = ProviderCatalog.Presets.Single(p => p.Id == "dashscope");
var capabilities = ProviderGeneration.Capabilities(profile);
var configured = ProviderGeneration.Validate(profile with
{
    TopP = 0.9,
    TopK = 30,
    PresencePenalty = 0.2,
    Seed = 42,
    Stop = ["\n\nEND"]
});
```

| Transport | Sampling and penalty fields | Stop sequences |
| --- | --- | --- |
| [OpenAI Chat](https://developers.openai.com/api/reference/resources/chat/subresources/completions/methods/create) and compatible endpoints | `temperature`, `top_p`, `frequency_penalty`, `presence_penalty`, `seed` | `stop`, up to four |
| [DashScope Chat](https://www.alibabacloud.com/help/en/model-studio/qwen-api-via-openai-chat-completions) | Chat fields plus `top_k` on DashScope hosts under `aliyuncs.com` | `stop`, up to four |
| [OpenAI Responses](https://developers.openai.com/api/reference/resources/responses/methods/create) | `temperature`, `top_p` | Unsupported |
| [Anthropic Messages](https://platform.claude.com/docs/en/api/migration-2026-10-21) | Existing `2023-06-01` header. Choose either `temperature` or `top_p`. Optional `top_k` | `stop_sequences`, up to four |
| [Gemini GenerateContent](https://aistudio.google.com/api-reference/generate-content) | `generationConfig` contains `temperature`, `topP`, `topK`, `frequencyPenalty`, `presencePenalty`, `seed` | `generationConfig.stopSequences`, up to five |
| [Native Ollama](https://github.com/ollama/ollama/blob/main/api/types.go) | `options` contains `temperature`, `top_p`, `top_k`, `frequency_penalty`, `presence_penalty`, `seed`. An explicit `/v1` uses OpenAI Chat rules | `options.stop`, up to four |

These are client limits and protocol capabilities. Individual models may ignore or reject some settings. In particular, some reasoning models require default sampling, and Anthropic's newer `2026-10-21` API removes its sampling controls. Leave parameters unset to use a model's defaults. Prefer tuning one of temperature and nucleus sampling at a time. A fixed seed cannot guarantee identical output.

- `Temperature` accepts 0–2, or 0–1 for Anthropic. `TopP` accepts values above zero through one. `TopK` accepts 1–100. Both penalties accept −2 through 2. Numbers must be finite. `Seed` is a nonnegative 32-bit integer.
- `Stop` is an array of distinct, nonempty strings. Each accepts up to `ProviderGeneration.MaxStopLength` (256 UTF-16 code units). Spaces, tabs and line breaks are significant. Other control characters and malformed Unicode are rejected. Set `Stop` to null to clear it. The transport sends exact strings and relies on the selected model to stop generation.
- The Codex harness and managed local preset expose no editable sampling controls. The running local server retains its host-selected temperature. All six advanced fields remain unavailable for both managed profiles. A separately configured Ollama or OpenAI-compatible local endpoint uses the corresponding protocol above.
- Each fallback uses its own profile. Arbitrary JSON, custom request bodies and header overrides are outside the generation settings contract. The serializer controls message, tool, credential, URL and stream handling independently.

## Turn contract

- Render `Text` and `Reasoning` as separate deltas. Persist each `Message` once before advancing the enumerator. The caller persists the user's input.
- The managed Flash model sometimes finishes a thought in the answer after the server closes its reasoning channel. When the server already supplied separate reasoning, the adapter holds up to 256 characters of the first plain line. A standalone `</think>` followed by a blank line and an answer selects the following answer for display. If that same line and delimiter repeat immediately, the adapter holds one exact copy until the next non-whitespace answer starts. An incomplete repeat, a different line or whitespace immediately after the second delimiter stays in the answer. This can delay the first text delta of a short reply. The marker can also be literal. Choose **Original local model reply** in the desktop app or concatenate `local_answer_prefix` and `text` in a JSON chat export to recover the exact response. The separate reasoning channel stays unchanged. Incomplete markers, code fences and ordinary provider replies are preserved. Text tags never authorize tool calls.
- The assistant's tool requests precede the callbacks. The host enforces authorization in `ExecuteTool`. Each result is published before the next callback. Corrupt or incomplete batches fail before execution. Unadvertised tools return an error without reaching the callback.
- `Usage` reports a single model round. Count cached input as a subset of input. `ActiveProvider` identifies the provider used for usage and fallback status events.
- An optional `RefreshContext` supplies live context before every model step. A context overflow may trigger one additional refresh with `recoverOverflow=true`. The request is retried only when smaller. Stable message IDs allow replay of same-turn provider metadata.
- Transient failures before output receive at most two retries per provider and round. An explicit fallback can receive the conversation and attachments. A successful switch applies for the rest of the turn. Cancellation or partial output prevents replay.
- Requests inline up to 2 MiB per attachment and 8 MiB total, preferring recent files. Unsupported and oversized attachments become visible placeholders on the wire. This leaves saved history intact.

From the `dotnet` directory, run `dotnet test tests/QwenPaw.Providers.Tests` for offline protocol fixtures. Real third-party credentials are unnecessary.
