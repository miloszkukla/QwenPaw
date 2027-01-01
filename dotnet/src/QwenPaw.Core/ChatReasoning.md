# Conversation reasoning effort

Each chat can remember a separate effort for each provider ID, exact model
name and transport kind. Changing the model under the same ID selects a
different entry. Switching back restores the earlier choice. A profile's
own reasoning default stays unchanged. Setting or clearing effort also
leaves the chat's provider pin unchanged.

## Host integration

Load the selected chat and its current provider. Use the same selection
order as the model request, including the chat pin and agent default.

```csharp
IReadOnlyList<string> choices = ChatReasoning.Options(provider);
string? selected = ChatReasoning.Preference(chat, provider);
ProviderProfile effective = ChatReasoning.Resolve(chat, provider);

// Persist an exact value from choices, or null to inherit this model's default.
chat = runtime.SetChatReasoning(chat, provider, effort);
```

An empty choices list means the route has no supported override.
`Preference` returns the saved explicit choice when it still applies.
`Resolve` preserves every profile field except the effective reasoning
effort. Apply it separately to the selected primary and fallback.
Workflows, paired devices and Advisor turns use their own reviewed
profiles. The resolver never opens a provider connection or reads account
credentials.

The host authorizes the caller. `PawRuntime.SetChatReasoning` reserves
the idle chat across hosts. `IPawStore.SetChatReasoning` rechecks the
conversation identity, current selection, model, transport, endpoint,
active runs and previous choice in one SQLite write transaction. An
active, waiting or archived chat cannot change effort. An active console
chat, imported console dialogue or ACP chat can use the same controls as
the model picker. Reload after a conflict. Repeating a completed edit is
idempotent.

## Native controls

| Route | Available controls |
| --- | --- |
| Codex CLI | `low`, `medium`, `high`, `xhigh`, `max` through the existing effort flag. |
| OpenAI Chat and compatible routes | `reasoning_effort`, normally `low`, `medium` and `high`. Model-specific choices also include `none`, `minimal`, `xhigh` or `max` where applicable. |
| Responses | `reasoning.effort` with the applicable model choices. |
| DashScope Chat | Effort choices follow the bundled model cards. `off` sends `enable_thinking=false`. Budget-only cards with a disable switch offer just `off`. |
| Ollama | The OpenAI-compatible `/v1` route uses Chat controls. Native Ollama has no override. |
| Anthropic, Gemini and managed local models | Existing profile behavior is retained. |

These are offline choices based on the native adapters and bundled
[Chat](../../../src/qwenpaw/providers/data/providers/openai.json),
[Responses](../../../src/qwenpaw/providers/data/providers/openai-response.json)
and [DashScope](../../../src/qwenpaw/providers/data/providers/dashscope.json)
model metadata. Individual accounts, CLI versions or custom compatible
endpoints can accept fewer values. No numeric reasoning budgets or
arbitrary provider parameters are introduced.

## Persistence

`ChatSpec.ReasoningPreferences` is an optional JSON array. Old chats need
no migration. Entries store only the provider ID, model, kind and effort.
IDs and model names are case sensitive and limited to 128 and 256 UTF-16
code units respectively. Each of the 32 slots holds a unique selection.
A new selection at capacity replaces the least recently edited slot.
Reset removes only the current entry and drops the array when empty.

The array is copied on read and write and compares by value across database
reloads. `ChatReasoning.Validate(chat)` verifies stored entries independently
of current provider availability. The JSON reader also rejects malformed
or oversized arrays. New chats and forks start without overrides. Save the
chat before setting its first choice. Renaming, pinning and archiving a chat
preserve the latest stored choices even when the caller has an older copy.
