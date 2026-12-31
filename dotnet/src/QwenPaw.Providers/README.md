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

## Turn contract

- Render `Text` and `Reasoning` as separate deltas. Persist each `Message` once before advancing the enumerator. The caller persists the user's input.
- The assistant's tool requests precede the callbacks. The host enforces authorization in `ExecuteTool`. Each result is published before the next callback. Corrupt or incomplete batches fail before execution. Unadvertised tools return an error without reaching the callback.
- `Usage` reports a single model round. Count cached input as a subset of input. `ActiveProvider` identifies the provider used for usage and fallback status events.
- An optional `RefreshContext` supplies live context before every model step. A context overflow may trigger one additional refresh with `recoverOverflow=true`. The request is retried only when smaller. Stable message IDs allow replay of same-turn provider metadata.
- Transient failures before output receive at most two retries per provider and round. An explicit fallback can receive the conversation and attachments. A successful switch applies for the rest of the turn. Cancellation or partial output prevents replay.
- Requests inline up to 2 MiB per attachment and 8 MiB total, preferring recent files. Unsupported and oversized attachments become visible placeholders on the wire. This leaves saved history intact.

From the `dotnet` directory, run `dotnet test tests/QwenPaw.Providers.Tests` for offline protocol fixtures. Real third-party credentials are unnecessary.
