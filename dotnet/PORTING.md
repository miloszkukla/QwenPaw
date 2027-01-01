# Native port status

This branch ports [QwenPaw 2.3.2b1 at f1489f0da](https://github.com/agentscope-ai/QwenPaw/tree/f1489f0daef7396e40e1fb9b1ca8a9f9ce4266a8) to .NET 11 and Avalonia 12.1.6. The original source remains in the repository so you can compare behavior and build with the same tokenizer, catalogs, templates and artwork. Start with the [native guide](README.md) or [portable build instructions](tools/QwenPaw.Package/README.md).

The desktop, command line, terminal UI and local services use the same C# host. You can close the desktop, inspect a conversation in the terminal and reopen the saved chat in Avalonia. The application uses a separate **QwenPaw.NET** profile. Keep the upstream data directory intact and review a migration preview before importing it.

![A reply after reopening a compacted chat, with the retained context breakdown](images/scroll-restart.png)

## How a turn works

1. [PawHost](src/QwenPaw.Host/PawHost.cs) loads the selected agent, conversation, provider and policy. The desktop and terminal pass an explicit tool mode for each turn.
2. [PawRuntime](src/QwenPaw.Runtime/PawRuntime.cs) admits one writer per conversation. It persists the request, coordinates approvals and cancellation, and publishes snapshots that clients can rejoin. A restarted process can inspect an interrupted run and its saved output. It does not resume a half-executed side effect.
3. [Scroll](src/QwenPaw.Scroll/README.md) projects a model window from committed history before each step. An over-budget prompt can fold tool results, archive complete older turns, update its index and optionally generate a continuation summary. The model can ask for exact evidence by sequence or tool call ID. The owner can inspect the complete saved transcript independently.
4. [ModelRouter](src/QwenPaw.Host/ModelRouter.cs) dispatches through the [IAgentLoop contract](src/QwenPaw.Core/Services.cs). Each successful tool call becomes evidence for the next step. The runtime can remeasure context, enforce a changed permission and charge usage to the appropriate model and purpose.

The C# runtime replaces AgentScope. Keeping the turn loop in the application lets every transport share Scroll, tool receipts, recovery and local approval rules. Microsoft Agent Framework is not a dependency. A new model adapter can implement the existing interface without replacing the UI or storage layer.

## Coverage by area

| Area | Native implementation | Boundaries |
| --- | --- | --- |
| Conversations | [Desktop](src/QwenPaw.Desktop), [CLI](src/QwenPaw.Cli), [full-screen terminal](src/QwenPaw.Tui/README.md), search, editable retry branches, queued follow-ups, [code, diagrams and formulas](src/QwenPaw.Desktop/MessageRendering.md), long pastes, drafts, attachments, model selection, [reasoning](src/QwenPaw.Core/ChatReasoning.md) and [session management](src/QwenPaw.Host/SessionDirectory.md) | The desktop is native Avalonia. Specialized screens still contain some English labels alongside the seven-language shell. Queued follow-ups are kept in memory and use Chat only or Scroll only. |
| Context | [Scroll](src/QwenPaw.Scroll/README.md), tiered eviction index, summaries, overflow recovery, headline parsing, long results, named sessions, [visual compaction](src/QwenPaw.Visual/README.md) and optional [decision model](src/QwenPaw.Decisions/README.md) | History analysis uses structured recall and bounded SQL. The Python REPL is omitted. A retention window limits model recall while preserving the original transcript. |
| Inference | [OpenAI-compatible Chat, Responses, Ollama, Anthropic and Gemini](src/QwenPaw.Providers/README.md), [Codex](src/QwenPaw.Harness/README.md), [local GGUF](src/QwenPaw.Local/README.md), [sign-in](src/QwenPaw.Authorization/README.md), [model probes](src/QwenPaw.ModelChecks/README.md) and [usage](src/QwenPaw.Storage/USAGE.md) | Capabilities depend on the adapter and model. A skipped probe does not establish support. Weights and account credentials are external. |
| Local work | [Workspace](src/QwenPaw.Workspace/README.md), [variables](src/QwenPaw.Variables/README.md), [project tools](src/QwenPaw.Host/ProjectFileTools.md), [editor and Git](src/QwenPaw.Coding/README.md), [terminal](src/QwenPaw.Terminal/README.md) and [checkpoints](src/QwenPaw.Checkpoints/README.md) | Project access is explicit and each file operation needs local approval. The embedded shell terminal supports Linux and Windows. Git actions require Git. |
| Memory and skills | [Notes, recall and digests](src/QwenPaw.Memory/README.md), [PowerContext](src/QwenPaw.PowerContext/README.md), [external memory](src/QwenPaw.RemoteMemory/README.md), [proactive suggestions](src/QwenPaw.Proactive/README.md), [skills](src/QwenPaw.Market/README.md) and [shared pool](src/QwenPaw.Market/SkillPool.md) | Some skills and connectors require their own dependencies or service accounts. Imported instructions and code require review. |
| Agent work | [Goals and missions](src/QwenPaw.Loops/README.md), [workflow modes](src/QwenPaw.Modes/README.md), [Advisor](src/QwenPaw.Advisor/README.md), [Teams](src/QwenPaw.Teams/README.md), [mailbox](src/QwenPaw.Mailbox/README.md), [Inbox](src/QwenPaw.Inbox/README.md), [tool batches](src/QwenPaw.Batch/README.md), [plans](src/QwenPaw.CloudPlans/README.md) and [remote agents](src/QwenPaw.CloudAgents/README.md) | Background work is owned by a running host. Review ambiguous outcomes before retrying external operations. |
| Connections | [Local API](src/QwenPaw.Api/README.md), [owner API](src/QwenPaw.ManagementApi/README.md), [MCP](src/QwenPaw.Mcp/README.md), [ACP client and server](src/QwenPaw.Acp/README.md), [channels and scheduling](Integrations.md), [additional adapters](Channels.md), [voice and SIP](Telephony.md), [mobile](RemoteAccess.md) and [Team Hub](src/QwenPaw.HubClient/README.md) | Use the documented native routes and configuration. Exact wire compatibility with every upstream console endpoint and external service is unverified. |
| Apps and media | [Kanban](src/QwenPaw.Kanban/README.md), [data](src/QwenPaw.Data/README.md), [documents](src/QwenPaw.Documents/README.md), [Creator](src/QwenPaw.Creator/README.md), [interactive answers](src/QwenPaw.OpenUI/README.md), [speech](src/QwenPaw.Speech/README.md), [dictation](src/QwenPaw.Media/Microphone.md) and [desktop pet](src/QwenPaw.Pet/README.md) | Native renderers handle supported formats and widgets. Audio, transcription and creative services need the corresponding devices, programs or providers. |
| Browsing and devices | [Web](src/QwenPaw.Web/README.md), [browser](src/QwenPaw.Browser/README.md), [Chrome attachment](src/QwenPaw.Chrome/README.md), [screenshots](src/QwenPaw.ScreenCapture/README.md) and [computer use](src/QwenPaw.ComputerUse/README.md) | OS permissions and native helpers vary. Linux screenshot capture requires a local X11 display. |
| Import and operations | [Profile transfer](src/QwenPaw.Portability/README.md), [storage and legacy chats](src/QwenPaw.Storage/README.md), [Codex and Qoder import](src/QwenPaw.AgentImport/README.md), [plugins](src/QwenPaw.Plugins/README.md), [statistics](src/QwenPaw.Storage/AgentStats.md) and [diagnostics](src/QwenPaw.Diagnostics/README.md) | Native plugins use their own contract. Existing Python SDK plugins need adapters. Verify the migration report and restore into a fresh profile. |

## Reproduce the checks

From the repository root, use a .NET 11 SDK.

```sh
cd dotnet
dotnet build QwenPaw.slnx -c Release -warnaserror -m:2
dotnet test QwenPaw.slnx -c Release --no-build -m:2
```

The automated suite uses temporary data and includes headless Avalonia rendering, real loopback sockets, SQLite reopen and contention tests, managed and native process fixtures and temporary Git repositories. The default run does not send prompts to Codex or download model weights. Platform-specific tests and tests needing local assets can be skipped.

The following opt-in checks use the installed Codex CLI's signed-in account and can consume its allowance. The test data is synthetic. A disposable QwenPaw profile keeps test conversations separate from ordinary QwenPaw use. The CLI continues to use its existing Codex login.

```sh
dotnet run --project src/QwenPaw.Cli -c Release -- auth model codex status
dotnet run --project tests/QwenPaw.Live -c Release -- codex
dotnet run --project tests/QwenPaw.Live -c Release -- codex --summary
dotnet run --project tests/QwenPaw.Live -c Release -- codex --long-result
dotnet run --project tests/QwenPaw.Live -c Release -- codex --session
dotnet run --project tests/QwenPaw.Live -c Release -- codex --project
```

See the [Scroll verification guide](src/QwenPaw.Scroll/README.md#verification) for the visual, SQL, multilingual summary and CPU checks. For UI debugging, start a Debug build with `XAML_MCP=1` in a trusted environment. Release packages exclude the debugger.

## Validation scope

Linux x64 is the native test platform. The packaged Linux arm64 build also ran under QEMU user-mode emulation and the Windows x64 build under Wine. In both environments the CLI initialized a profile and ran diagnostics, and the desktop rendered its welcome screen. These checks leave native Windows, macOS and ARM hardware unverified.

Tests used a virtual X11 display and synthetic documents. They did not read an owner's screen or record an owner's microphone. Synthetic handlers and loopback fixtures exercise integrations without contacting real recipients. No live third-party messaging or calling accounts were required. Cross-publishing an unsigned archive for another platform checks its contents. It does not establish that the OS, device permissions or display environment work on a particular machine.
