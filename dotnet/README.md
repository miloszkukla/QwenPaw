# QwenPaw for .NET 11

This branch contains a native C# port in this directory. The existing upstream checkout supplies the Qwen tokenizer data, provider catalog, agent templates, bundled skills and branding at build time. Keep the whole repository when building. The native runtime has no Python, Node.js or AgentScope dependency.

## Quick start

Install a .NET 11 SDK and run these commands from the repository root.

```sh
cd dotnet
dotnet build QwenPaw.slnx -c Release
dotnet run --project src/QwenPaw.Cli -c Release -- init
dotnet run --project src/QwenPaw.Cli -c Release -- help
```

The first launch creates a separate local profile under the platform's local application data directory in `QwenPaw.NET`. Pass `--profile <directory>` or set `QWENPAW_DOTNET_HOME` to select another one. Keep profiles private. Databases, workspaces, job payloads, checkpoints and exports can contain personal data.

### Model setup

The default provider runs locally. Installation is explicit. The first command below downloads approximately 1.6 GB. It verifies the GGUF and the native runtime before use. Starting the app alone never installs a model.

```sh
dotnet run --project src/QwenPaw.Cli -c Release -- models install
dotnet run --project src/QwenPaw.Cli -c Release -- chat "What files are in my workspace?"
```

For an existing, trusted llama.cpp installation, set both `QWENPAW_LLAMA_SERVER` and `QWENPAW_GGUF` to absolute file paths. Custom assets bypass the built-in release pins. See [local models](src/QwenPaw.Local/README.md).

With the Codex CLI already signed in, select the Codex provider explicitly.

```sh
dotnet run --project src/QwenPaw.Cli -c Release -- chat --provider codex "Reply with a short greeting."
```

Codex uses the current CLI login and account allowance. Ephemeral CLI sessions share that login. This sends the supplied conversation context, workspace excerpts, tool descriptions and any subsequent tool results to the selected model. The Codex harness uses a temporary working directory with its own tools disabled. QwenPaw retains the transcript and handles tool approval. The preset requests `gpt-6.3-astra`, maximum reasoning effort and the fast service tier. Access depends on the signed-in account.

Other choices include DashScope, Ollama, OpenAI chat and Responses endpoints, Anthropic and Gemini. Use `models catalog`, `models preset <id> [model]`, `models discover <id>` or `models add <id> <kind> <url> <model> [key-variable]`. Supply the name of an environment variable that holds the API key. Use `models use <id>` to change the current agent's default. See [provider contracts](src/QwenPaw.Providers/README.md).

### Scroll

The application owns the agent loop. Before every model step it selects a window from the committed SQLite transcript and the active tool catalog. This keeps compaction, approvals, cancellation and recovery independent of the model protocol. Scroll is enabled by default for agents with tools and `recall_history` available.

Use `/context`, `/compact [focus]`, `/compact_str`, `/history [words]`, `/message <seq>` and `/usage` while chatting. You can also use the CLI with a chat ID, which is printed on the error stream when a chat starts.

```sh
dotnet run --project src/QwenPaw.Cli -- chats list
dotnet run --project src/QwenPaw.Cli -- context <chat-id>
dotnet run --project src/QwenPaw.Cli -- compact <chat-id> "Keep the deployment decision"
dotnet run --project src/QwenPaw.Cli -- history <chat-id> search deployment
dotnet run --project src/QwenPaw.Cli -- history <chat-id> expand 1 12
dotnet run --project src/QwenPaw.Cli -- scroll budget 0.8 0.1
```

The default trigger is 80% of estimated model context. Scroll pre-trims old tool output, preserves complete recent turns, indexes older ranges, and can request a continuation summary from the active model. The original messages stay available. Summary generation is an additional model request. Use `scroll summaries off` to disable it. The estimate uses the upstream Qwen tokenizer and approximate protocol and media overhead. Precise counts vary by model. The recall tool supports sessions, search, sequence expansion, tool output, date calculations and cursor-based pagination. The agent has no general-purpose Python history evaluator.

### Data and integrations

- [Storage and migration](src/QwenPaw.Storage/README.md) covers chat import from an upstream agent directory, interrupted runs and SQLite backups. Use `import <upstream-workspace>` after selecting the destination agent. The `backup` and `restore` commands transfer the conversation database only.
- [Workspace](src/QwenPaw.Workspace/README.md), [memory](src/QwenPaw.Memory/README.md) and [skills](src/QwenPaw.Market/README.md) explain file guards, linked notes, opt-in capture and skill review. Approved shell commands run with host OS permissions. Shell access starts disabled.
- [Scheduled tasks, MCP, channels and checkpoints](Integrations.md) describes the independent native adapters. Only one scheduler can own a profile at a time. Use `cron serve` or `serve` to process due jobs. Scheduled runs deny requests that need interactive approval. A stored MCP server must be explicitly trusted on connection.
- [Inbox and background tasks](src/QwenPaw.Inbox/README.md) documents task ownership, artifacts and trace retention.
- [Coding projects](src/QwenPaw.Coding/README.md) use the local Git executable. [Web search and page retrieval](src/QwenPaw.Web/README.md) are disabled by default.
- [Loopback API](src/QwenPaw.Api/README.md) lists implemented routes and compatibility limits. Set a private `QWENPAW_API_TOKEN` before using `serve`. Only the health endpoints allow anonymous access.

## Tests

```sh
dotnet test QwenPaw.slnx -c Release -m:2
```

Automated tests use temporary profiles, local sockets, simulated transports, and temporary Git repositories. The managed model tests skip large optional assets when absent. The following explicit smoke tests use real models. They archive a random value, reopen the chat, require a recall tool exchange and verify the exact answer.

```sh
dotnet run --project tests/QwenPaw.Live -c Release -- codex
dotnet run --project tests/QwenPaw.Live -c Release -- local http://127.0.0.1:8080/v1 QwenPaw-Flash-2B
```

The second command expects an existing loopback OpenAI-compatible test endpoint. The built-in private model process uses a separate per-launch credential.
