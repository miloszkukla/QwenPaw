# QwenPaw for .NET 11

This branch contains a native C# port in this directory. The existing upstream checkout supplies the Qwen tokenizer data, provider catalog, agent templates, bundled skills and branding at build time. Keep the whole repository when building. The native runtime has no Python, Node.js or AgentScope dependency.

See [native port status](PORTING.md) for the architecture, feature coverage, differences from upstream and verification steps.

![Avalonia desktop with the Scroll inspector open on an archived conversation](images/scroll.png)

## Quick start

Install a .NET 11 SDK and run these commands from the repository root.

```sh
cd dotnet
dotnet build QwenPaw.slnx -c Release
dotnet run --project src/QwenPaw.Desktop -c Release
dotnet run --project src/QwenPaw.Cli -c Release -- init
dotnet run --project src/QwenPaw.Cli -c Release -- help
```

The first launch creates a separate local profile under the platform's local application data directory in `QwenPaw.NET`. Pass `--profile <directory>` or set `QWENPAW_DOTNET_HOME` to select another one. Keep profiles private. Databases, workspaces, job payloads, checkpoints and exports can contain personal data.

### Build a portable copy

From `dotnet/`, run the packager for the machine that will run QwenPaw.

```sh
dotnet run --project tools/QwenPaw.Package -c Release -- linux-x64
dotnet run --project tools/QwenPaw.Package -c Release -- win-x64
dotnet run --project tools/QwenPaw.Package -c Release -- osx-arm64
```

The tool accepts x64 and arm64 for Linux, Windows and macOS. Omit the target to use the current runtime identifier. The optional second argument selects the output directory, which defaults to `artifacts/`. It publishes both entry points into a clean temporary directory, verifies shared files match and writes a self-contained archive with a SHA-256 checksum. Extract the complete archive. No SDK, weights, credentials or profile files are bundled. These development builds are unsigned. See the [launch instructions](tools/QwenPaw.Package/README.md).

### Desktop

In an extracted portable build, `qwenpaw desktop` starts the adjacent Avalonia app. Use `qwenpaw desktop --profile "/path/with spaces"` for a separate profile. From source, run the desktop project directly as shown in [Quick start](#quick-start).

Closing the main window asks whether to keep the app running or quit. **Remember my choice** saves the answer in this profile. Change it in **Settings → Appearance → When closing the window**. Keeping the app open lets in-progress chats, scheduled jobs and connected services continue. Quitting stops work owned by this app.

Use the tray menu to show the window, review the earliest expiring tool request or quit. **View pending approvals** opens the conversation for review. It grants no permissions. With no pending requests, it opens the inbox. Windows and macOS can hide the window when the native menu is available. Linux keeps it minimized so it can be restored even on desktops without [tray support](https://docs.avaloniaui.net/controls/navigation/trayicon).

Enable **Settings → Appearance → Remind me about pending approvals** for a small desktop reminder while QwenPaw is hidden or minimized. The app shows it once per pending request, for up to 15 seconds. The reminder omits chat names, tool details and arguments. **Review request** opens the matching conversation if the request is still waiting. Dismissing a reminder leaves the request pending. These reminders are off by default and run inside the desktop app without using a system notification service.

Open **Models** to download QwenPaw-Flash 2B, use your existing Codex login, or set up another provider. Pick an agent from the top left. Use **Context** in chat to inspect Scroll, search earlier conversations, recover a tool result, or request compaction. **Workspace** includes files, memory notes, daily digests and checkpoints.

**Models → Context → Conversation titles** can ask the selected model to name a new local chat after its first successful reply. This is off by default. Each title adds a separate model request with up to 500 characters of your opening text. It omits attachments, tools and workspace files. The app records usage under `title` and keeps the existing name on failure or a manual rename. The desktop updates in the background. The CLI waits for the title before exiting. Run `titles` to inspect the setting, `titles on [timeout-seconds]` to enable it (1–600 seconds, default 30), or `titles off` to turn it off for the current agent.

The composer starts with the agent's configured tools. Click the tool mode to cycle between the modes available to that agent. Prior chat messages, including earlier tool results, remain conversation history. Use a new chat for a clean start.

| Composer mode | CLI flag | What the model receives |
| --- | --- | --- |
| Tools on | Default | The agent's tools, workspace context and Scroll when enabled |
| Chat only | `--no-tools` | Recent conversation without tools or automatic workspace context |
| Scroll only | `--scroll-only` | Conversation and the recall tool, without other tools or automatic workspace context |
| Choose tools | `--tool read_file` | Chat and only the checked built-ins. Repeat the flag to add more tools. |
| Skill only | `--skill-only` | Select a skill to see this checkbox. The model receives the reviewed instructions, recent chat and attachments |

On a CPU, a large tool catalog can take longer to process than the answer takes to generate. Try **Scroll only** for conversations that need history recall. The managed Flash model uses a 64-token reasoning budget to help llama.cpp separate reasoning from the visible answer.

Use Enter to send, Shift+Enter for another line and Escape to stop a response. Ctrl+N creates a chat, Ctrl+K focuses search, Ctrl+B toggles the sidebar and Ctrl+, opens settings. Use Command on macOS. Choose System, Light or Dark under **Settings**.

When a local reply is running, choose **Queue** or press Ctrl+Enter (Command+Enter on macOS) to send a text follow-up after the reply finishes. Check the mode shown on the button. **Chat only** stays in chat mode. **Scroll only** can recall history for the same agent. Queued messages cannot use workspace tools or inherit one-time permissions. Send commands, attachments and project requests separately.

Use the arrows to reorder queued messages. **Stop queue**, switching away from the conversation, minimizing the window, a failed turn or a change to the model or history stops automatic sending. The pencil opens an unsent item in an empty composer for review. The queue holds up to 50 messages across chats, each up to 16,384 characters, in memory until you quit.

In the chat menu, **Retry in a new branch** copies the conversation up to the last request. Review that request and its attachments in the new composer before sending. The original conversation keeps its reply and its draft. Previously executed actions stay in effect, and Scroll can still search the original conversation.

When you paste more than 10,000 characters, choose whether to insert the text at the selection, attach it as a Markdown file or cancel. You can review the result before sending.

Select part of an assistant reply or code block and choose **Quote to follow-up** or press Alt+Shift+Q. The selection becomes an editable Markdown quote at the end of the current draft. Escape dismisses the quote action.

On a completed code block, **Copy code** and **Save code** use the displayed source without the Markdown fences. The file picker suggests a name from a list of known extensions. Unknown languages use `block.md`. Review the code before running it.

The desktop colors C#, JavaScript, TypeScript, Python, JSON, SQL, shell, diff, HTML and XML locally. Larger blocks and unsupported languages stay selectable as plain code.

Small Mermaid diagrams and single-line formulas can open as [native previews](src/QwenPaw.Desktop/MessageRendering.md). Toggle **Preview** to inspect or quote the source. Copy and save always use the source.

On the first line of a local chat draft, press **Up** to recall an earlier prompt from that conversation. On the last line press **Down** to move toward the original draft. Editing a recalled prompt starts a new draft. Attachments stay in place. Text selections, input composition, modifier keys and slash commands keep their normal editing behavior.

On supported models, open the composer’s model picker and choose **Reasoning effort**. The choice applies to this conversation’s selected provider and model. Switch models and return to restore the previous effort. **Model default** clears just that choice. You can also use `/model reasoning`, `/model reasoning medium` or `/model reasoning reset`. In the CLI, `chats reasoning <chat-id>` lists the available values. Append an effort or `--default` to change it. Custom endpoints can reject unsupported efforts.

Select **Task mode → Choose tools** to see how much context the tool definitions take. The choices apply to one message and stay with its draft. Include `recall_history` if you need Scroll. Automatic workspace notes, memory capture, extensions, delegation, interactive answer prompts, visual compression and provider fallback are off for this request. Configured workspace rules, tool approvals and optional decision reviews still apply. Selecting a file tool grants access to the agent’s permitted workspace paths.

In the CLI, run `qwenpaw chat --list-tools`. For example, `qwenpaw chat --provider codex --tool list_files --tool read_file "Read the invoice in this workspace"` offers two tools. The selection lasts for this CLI invocation. Write and shell tools require interactive approval. Use `//` to send a literal leading slash.

Use **Find in chat** or Ctrl+F to search one conversation. Ctrl+Shift+F searches this agent’s active or archived chats. Open a match to see the original messages around it, including older turns compacted by Scroll. **Jump to latest** returns to the live conversation. The search reads visible text locally and leaves drafts and model context unchanged.

From the terminal, use `chats find "launch date"`. Add `--chat <id>` to narrow the results or `--archived` to search archived chats. Pass the returned `next_before` as `--before <seq>` to continue a bounded scan, even if a page returned no matches. Rows over 64 MiB are counted as skipped.

![New conversation in dark mode](images/welcome.png)

### Manage sessions

Choose **Manage sessions** beside **Recent** in the sidebar. Filter by chat name, user and channel, or switch between active and archived conversations for this agent. Click a title to open its messages. Use the row actions to rename, archive, restore or delete. A selection covers just the visible page and resets when you filter or change pages. Review the exact list before confirming permanent removal. Deletion includes Scroll history, draft text and files received in the app.

The CLI returns a revision with each session. Supply the reviewed IDs and revisions in pairs, up to 100 per command. Leave out `--archived` to list active conversations. If the selection has changed, review a fresh listing. Operations report individual outcomes if a chat changes or becomes busy during cleanup.

```sh
qwenpaw sessions list --user local --channel console --archived --limit 25
qwenpaw sessions delete <id> <revision> <another-id> <another-revision> --confirm
```

### Desktop pet

Open **Settings → Desktop pet → Show Snowpaw** to display the bundled companion for this session. Drag to move it. **Open chat** returns to the selected chat, and **Hide** or Escape closes the companion. **Reduce motion** and **Show status labels** are remembered locally. Labels show activity or a pending review without displaying messages, filenames or tool arguments. Approvals stay in chat.

**Open folder** and **Open ZIP** load a [local pet package](src/QwenPaw.Pet/README.md) for the current session. The app reads the manifest and sprite sheet locally. It does not install code or start the companion automatically.

### Import Codex or Qoder

Open **Settings → Local profile → Import Codex or Qoder** and choose a local data directory. Review the preview and check individual items. The preview can contain private text. Codex reads its local `sessions` and `archived_sessions` folders. Qoder reads `projects` and optionally an IDE user data folder. The importer never looks up an account, calls a provider or connects to an agent.

```sh
qwenpaw import codex /path/to/codex-export
qwenpaw import codex /path/to/codex-export --apply FINGERPRINT --item CONVERSATION_KEY --item SKILL_KEY
qwenpaw import qoder /path/to/qoder-export --user-data /path/to/qoder-data
qwenpaw import drafts
qwenpaw import discard DRAFT_KEY --confirm
```

The fingerprint binds the preview to the selected source and destination agent. Changed snapshots require a fresh review. Duplicate selections from an earlier import are skipped. Conversations start under **Archived** with plain user and assistant messages. Restored chats and their forks can use Scroll for their own history, with workspace, fallback and external tools disabled. The chosen model receives history when you continue a conversation. **Imported drafts** lets you read or discard inactive items. No tools, jobs or connections are installed. See the [transfer limits and supported formats](src/QwenPaw.AgentImport/README.md).

### Interactive answers

Turn on **Settings → Interactive answers** for the selected agent to let the model propose a form, calculator, editable table or chart in a local chat. You can try different values and inspect a chart with the arrow keys. Use **Reset** to start over or **View source** to inspect the model's answer. Edits live only in that view.

An answer button can update the controls or prepare a draft. Review the draft, including any form data, before pressing **Send**. An existing draft or pending attachment is preserved. Keep private details out of generated forms. The renderer runs no scripts and opens no links. Unsupported or incomplete blocks stay as text.

The CLI can request the same [OpenUI format](src/QwenPaw.OpenUI/README.md) with `chat --openui` and prints its source. Run `dotnet run --project tests/QwenPaw.Live -c Release -- codex --openui` for a signed-in Codex check that changes a slider and verifies the calculated total and draft.

![Interactive guest calculator and draft button](images/openui.png)

### Terminal

Run `dotnet run --project src/QwenPaw.Cli -c Release -- tui` in an interactive terminal. Use `tui --resume <chat-id-prefix>` to reopen a conversation. Press Esc to interrupt generation and type `/help` for the chat and inspection commands. See the [terminal guide](src/QwenPaw.Tui/README.md).

With a packaged build, running `qwenpaw` in an interactive terminal opens the same chat. Use `qwenpaw help` for the command list. Redirecting input or output keeps the no-argument help screen.

### Work on a project

In **Coding**, select a trusted project folder outside the private profile, then choose **Ask about project**. The composer shows the selected folder for your next message. Clear the selection or switch chats to discard it. Review each action in the chat. The desktop file editor and Git controls work independently.

```sh
qwenpaw .
qwenpaw tui ./sample-project
qwenpaw chat --project ./sample-project --provider codex "Read notes.md and correct the duplicate word."
```

The terminal keeps that folder for the explicit session. These commands do not update the project saved in the desktop app. The local reviewer approves each folder listing, text read, exact replacement or new file. A declined or expired request ends tool access for that turn. A replacement needs the snapshot from a successful read in the same turn. Another edit to the file makes that snapshot stale. Keep sensitive data out of project files you share. Approved content and tool arguments enter the model conversation and remain in its history.

The [project tools](src/QwenPaw.Host/ProjectFileTools.md) respect the agent's list, read, edit and write preferences. The project turn uses the selected model, these file tools and optional Scroll recall. It skips workspace context, shell access, plugins, network tools, external memory, automatic titles, delegation, Advisor and fallback providers. Scroll summaries generated during that turn use the selected model. Future turns and manual summaries use their own settings.

### Goals and missions

The workflow button in the composer opens **Goals and missions**. Use `/goal <objective>` to start work with an independent check. Use `/mission <objective>` to plan stories first. Review each story, its dependencies and acceptance criteria before confirming the displayed plan revision. A different or stale revision cannot start it.

```sh
dotnet run --project src/QwenPaw.Cli -c Release -- goal --provider codex --max-iterations 3 "Check the totals in the inventory"
dotnet run --project src/QwenPaw.Cli -c Release -- mission --provider codex "Prepare a report from the workspace"
# Use the chat ID, mission ID and revision printed with your plan.
dotnet run --project src/QwenPaw.Cli -c Release -- mission --chat CHAT_ID confirm MISSION_ID --revision 2
dotnet run --project src/QwenPaw.Cli -c Release -- mission --chat CHAT_ID status
```

Each stage has its own archived conversation. The verifier gets read-only tools, a host log of tool names and counts, and access to the current submission. An incomplete log is marked as such. Worker changes still use the agent’s approval rules. The default limits are 20 attempts and 300,000 reported tokens. Override them with `--max-iterations`, `--max-tokens`, `--max-tool-calls` and `--timeout-seconds`. Token totals are checked between stages so the last stage can overshoot. Time spent waiting for plan review is excluded. Use `status`, `pause`, `resume`, `cancel` or `list` after the command name and chat ID. Interrupted attempts go to verification before a retry.

In ordinary chat the third identical tool request is declined with a reminder and the fourth stops the run. Configure this under **Goals and missions** or use `loop repetition off`. Optional `loop rubric on 1` asks the model to review a text-only answer once, within the agent’s step limit. Optional `loop create-goal on` enables an approval-required tool that saves a proposal. Start it separately with `/goal run <id>`. See the [loop controls](src/QwenPaw.Loops/README.md).

### Optional workflow modes

Open **Goals and missions → Optional workflows** or run `qwenpaw modes on` for the current agent. Select a mode and choose **Prepare in chat**. The command appears in the composer for review. You can also use the following examples in a local chat with Tools on.

| Command | Behavior |
| --- | --- |
| `/autopilot Build a report from the two input files` | Define requirements, plan, implement, run checks, review and clean up. Use `--skip-qa` or `--skip-validation` to omit the corresponding phase. |
| `/ralph Reconcile customer totals in the report` | Prepare user stories. Review the plan before sending `/ralph resume`. Each story gets independent verification. |
| `/ultraqa --custom "dotnet test"` | Request the exact check at the workspace root. Diagnose a failure, repair and check again. A pass requires an approved successful shell result. |
| `/ultrawork Compare the two proposed estimates` | Run two independent inspections and have a lead worker combine the findings. |
| `/team 3:executor Improve the release notes` | Plan, hand off requirements to the team, integrate the result and get three independent reviews. |

Each message runs up to six phases. A phase may use several model calls. At most three inspectors run concurrently and one worker integrates edits in the agent’s workspace. There are no automatic Git merges. Workers have separate archived conversations and limited tools. Edits and shell commands use the existing approvals. QA needs shell access and an interactive session.

Use the mode name with `status`, `pause`, `resume`, `cancel` or `reset`. For example, run `qwenpaw modes ralph --chat <id> status`. After interruption the host checks registered workers before starting new work. If it cannot verify completion, inspect the workspace before authorizing a fresh attempt. See the [workflow engine](src/QwenPaw.Modes/README.md) for phase budgets and recovery details.

### Cloud plans

Select a local chat and open **Apps → Cloud plans**. Paste resource estimates or a product requirements edit in the [draft formats](src/QwenPaw.CloudPlans/README.md). To let the agent draft them, turn on **Allow the agent to propose edits in this chat**. The app asks before saving each tool edit and blocks further tool use that turn. **Refresh** shows the stored draft. Decisions, reviews and story results are separate owner actions. Plans, notes and decisions stay in the local profile. No command in this section contacts a cloud service or grants permission to deploy.

```sh
qwenpaw chats create --provider codex "Plan the inventory service"
qwenpaw cloud plans CHAT_ID on
qwenpaw cloud plans CHAT_ID compare 0 tables.json names.json
qwenpaw cloud plans CHAT_ID show
qwenpaw cloud plans CHAT_ID choose 1 2 "Keep the second estimate for review"
qwenpaw cloud plans CHAT_ID edit 2 requirements.json
qwenpaw cloud plans CHAT_ID review 3
qwenpaw cloud plans CHAT_ID passed 4 US-001
qwenpaw cloud plans CHAT_ID history
```

Use the revision printed by **show** for each decision. In this example, `choose 1 2` selects the second proposal from revision 1. Expiry after an hour leaves the estimate unselected. Archiving disables plan tools and preserves the record. Clearing or deleting the chat removes its plan and revision history.

### Remote cloud agents

Open **Connections → Cloud agents** to add a public HTTPS A2A destination. **Browse Skills Hub** and **Read public card** request public metadata only after confirmation. The catalogue is untrusted. Verify the destination before saving it. Saving a registration leaves it disconnected. **Connect cloud agents** offers selected aliases to one active local chat until disconnect, chat reset, archive, registration change or exit. Connecting the same chat in another process replaces its previous connection.

```sh
qwenpaw cloud register inventory https://inventory.example.org/agent --auth bearer --key-variable PAW_INVENTORY_TOKEN
qwenpaw cloud list
qwenpaw chat --provider codex --trust-cloud inventory
qwenpaw cloud remove inventory
```

In chat, `a2a_list` reads local metadata. Every `a2a_discover` and `a2a_call` asks for approval of the destination and request, including any continuation context. A remote request can incur charges or change cloud resources. Stopping local reads cannot undo a request the service has accepted. The [text client](src/QwenPaw.CloudAgents/README.md) supports anonymous, bearer, API key and Alibaba gateway destinations. Gateway mode requires a dedicated variable holding a pre-issued bearer.

### External agents over ACP

Use **Connections → ACP → Add runner** to register a trusted program, its working directory, arguments and optional environment variable names for the current agent. Use **Connect runners** to review and select which programs the agent may request for this desktop session. The CLI also supports interactive delegation.

```sh
qwenpaw acp register reviewer /absolute/project --timeout 180 -- /absolute/agent --acp
qwenpaw acp runners
qwenpaw chat --trust-acp reviewer
qwenpaw acp remove reviewer
```

In the terminal, repeat `--trust-acp` to select multiple runners. The named [ACP tools](src/QwenPaw.Acp/README.md) require approval for every action. An external program has your operating system privileges and may access its own credentials or use the network. Give it a dedicated working directory and check the command before connecting. A program can perform actions outside ACP without asking QwenPaw. Only connect software you trust.

Sessions are scoped to one local chat. You can start, message, check status, answer a single permission request, cancel or close. Archiving or deleting the chat closes its runners. Disconnecting or exiting shuts down the agent’s pool. The app remembers definitions locally and forgets trust on exit. Profile transfers omit both.

### Visible Chrome tab

For the optional [Chrome companion](src/QwenPaw.Chrome/README.md), run `qwenpaw chrome export ./qwenpaw-chrome` with the installed CLI. Register the manifest and load the unpacked extension following the platform instructions. The export only writes files in a new directory.

Open **Connections → Chrome**. Enter one HTTPS origin, start pairing and send your question in chat. Switch to a page at that origin and enter the displayed code in **QwenPaw Visible Tab**. Leave its popup open to review each action. From an interactive terminal, use `qwenpaw chat --chrome-tab https://docs.example.org "How far have I scrolled?"`.

Access is limited to this turn, tab and document. Closing the popup, changing chats or pressing **End sharing** revokes it. The model may request page dimensions and reading progress, one scroll step or text you deliberately select and approve. Approved results enter the chat. The separate Browser connection uses an isolated profile.

### Attach a screenshot

In an idle local chat with an image-capable model, choose **Task mode → Attach a screenshot**. Review the capture area, hide sensitive windows and click **Capture once**. The second dialog shows the exact PNG. **Attach to draft** adds that image to the composer. Remove it there or send the message separately. Sending shares the image with the selected model and stores it in the transcript.

The [capture service](src/QwenPaw.ScreenCapture/README.md) reads one Windows virtual desktop, macOS main display with existing recording permission, or local X11 root screen. It has no Wayland or window-only backend. Images stay in memory during review and are bounded to 1920 × 1200 and 2 MiB. Agents cannot request this operation.

### Computer use

On Windows and macOS, **Connections → Computer** can enable the optional [native desktop helper](src/QwenPaw.ComputerUse/README.md) for this app session. Supply the executable and a trusted release SHA-256, then enable the selected agent separately. The [helper source](../console/src-tauri/src/bin/qwenpaw-computer-use-helper.rs) is part of the upstream checkout. The .NET portable archives do not include this separate executable. This feature is unavailable on Linux.

Choose an image-capable model and **Chat → Task mode → Use this computer**. Check the task and model, then approve each action and application locally. Application discovery can share names and paths. Observations can send window content and screenshots. Reject sensitive tasks. Launching applications and saving permanent application grants are unavailable. Stop or leave the active chat to end a task. Already delivered input can still have effects.

Only the selected model receives this task. There is no model fallback, ordinary tool catalog, previous conversation, automatic memory or background delegation. The request, visible final answer and usage remain in the chat. Intermediate desktop actions and observations stay in memory during the task. This cannot prevent an external model from retaining submitted data or quoting it in an answer.

### Running tools

**Inbox → Running tools** shows eligible foreground calls across this agent’s chats in the current app. You can keep a call in the chat, move it to **Tasks** without restarting it, or ask it to stop. **Cancel tool** requests cancellation of just that invocation. The chat can continue with a cancellation receipt. Work already performed may still have effects. **Stop** in chat cancels the entire turn.

Automatic backgrounding is off by default. Turn it on in **Settings** to move an eligible call at half its timeout. Actions apply to the exact run and invocation you saw. Once the handoff completes, use **Inbox → Tasks** for cancellation and results. See the [local management API](src/QwenPaw.ManagementApi/README.md) for programmatic controls.

### Tool batches

Enable **Allow tool batches** in **Goals and missions** or use `loop batches on`. In full local chats, the model can run a sequence of tools with one `run_tool_batch` call. Supply actions inline or save a [workflow](src/QwenPaw.Batch/README.md) as a workspace JSON file. The file is read through the normal guarded `read_file` tool. Batches are off by default.

Each resolved action uses the agent’s tool rules, remaining budget and usual approvals. The approval dialog shows the resolved arguments, including any substitutions. The batch waits for each result before continuing. Scroll stores a single paired result. Interrupted batches leave an incomplete receipt, and completed writes remain in place. Check the workspace before retrying. Turn this off with `loop batches off`.

### Advisor mode

In **Goals and missions → Advisor settings**, select the planning and worker models and enable Advisor. Choose **Ask with Advisor** in the composer or enter `/advisor <task>`. The banner identifies both models. `/advisor on` also enables advice for the rest of the current chat in this process. Use `/advisor status`, `/advisor transcript` and `/advisor off` to inspect or end the session.

```sh
qwenpaw advisor models codex codex
qwenpaw advisor thinking inherit
qwenpaw advisor on
qwenpaw chat --provider codex "/advisor Check the totals in the inventory."
```

The [advisor](src/QwenPaw.Advisor/README.md) has no tools. The selected provider receives your task, tool descriptions, allowed workspace entry names and optional `ADVISOR.md` guidance. Reviews and worker questions can include recent chat and tool results. The worker receives a plan and actionable follow-ups as paired tool messages in its Scroll window. Each call counts towards usage. Plans and consultation limits reset when the process exits. Private plaintext transcripts under the profile’s `advisor` folder are excluded from profile exports. The ordinary chat model stays selected when you turn Advisor off.

### Model setup

Use **Models → CPU threads** or `qwenpaw models threads 2` to set the CPU thread count for both prompt processing and generation. The change applies when the local engine next starts. `qwenpaw models threads auto` uses up to eight threads, leaves a core free when possible and caps the count at two on a busy Linux host. The server uses a single request slot and turns off active polling.

The default provider runs locally. Installation is explicit. The first command below downloads approximately 1.6 GB. It verifies the GGUF and the native runtime before use. Starting the app alone never installs a model.

```sh
dotnet run --project src/QwenPaw.Cli -c Release -- models install
dotnet run --project src/QwenPaw.Cli -c Release -- chat "What files are in my workspace?"
```

For an existing, trusted llama.cpp installation, set both `QWENPAW_LLAMA_SERVER` and `QWENPAW_GGUF` to absolute file paths. Custom assets bypass the built-in release pins. See [local models](src/QwenPaw.Local/README.md).

Use **Models → Local files → Add GGUF** for your own standalone GGUF v2 or v3 chat models. Registration checks the header and records the SHA-256 without copying the weights. Keep the original file in place. The pinned CPU runtime is installed separately if needed. Only one managed chat model stays loaded at a time. An active turn prevents switching the process to another file.

```sh
qwenpaw models local add study /absolute/path/to/model.gguf --sha256 "$PUBLISHER_SHA256"
qwenpaw models local install-runtime study
qwenpaw models test gguf-study --tools
qwenpaw chat --provider gguf-study --scroll-only "Which decision did we make earlier?"
qwenpaw models local validate study
qwenpaw models local list
```

The local adapter sends text only. **Test model** checks whether the selected file supports tool requests. The registry and weights stay outside profile backups. After restoring, register the same file with its original alias to reconnect the saved provider. `models local forget study --confirm` removes the reference after you move dependent agents and chats to another provider. It leaves the original file on disk.

In **Models → Codex**, select **Check login** to run `codex login status` without sending a prompt. The check reports the local login method, a signed-out or missing CLI, or an inconclusive result. It cannot verify current model access. **Test model** makes a real request. Sign in or out through the installed Codex CLI.

Windows can use `codex.exe` on `PATH` or a standard global npm installation. For other layouts, set `CODEX_BINARY` to the full path of the native executable before opening QwenPaw. See [Codex launch and profile details](src/QwenPaw.Harness/README.md).

```sh
dotnet run --project src/QwenPaw.Cli -c Release -- auth model codex status
dotnet run --project src/QwenPaw.Cli -c Release -- chat --provider codex "Reply with a short greeting."
```

Codex uses the current CLI login and account allowance. Ephemeral CLI sessions share that login. This sends the supplied conversation context, workspace excerpts, tool descriptions and any subsequent tool results to the selected model. The Codex harness uses a temporary working directory with its own tools disabled. QwenPaw retains the transcript and handles tool approval. The preset requests `gpt-6.3-astra`, maximum reasoning effort and the fast service tier. Access depends on the signed-in account.

Other choices include DashScope, Ollama, OpenAI chat and Responses endpoints, Anthropic and Gemini. Use `models catalog`, `models preset <id> [model]`, `models discover <id>` or `models add <id> <kind> <url> <model> [key-variable]`. Supply the name of an environment variable that holds the API key. Use `models use <id>` to change the current agent's default. See [provider contracts](src/QwenPaw.Providers/README.md).

For a configurable HTTP provider, choose **Models → Generation** to set output tokens, sampling and stop sequences. Controls follow the selected protocol. Services can impose tighter model-specific limits. To update settings from the terminal, send a JSON object with the fields you want to change. Set an optional field to `null` to clear it.

```sh
qwenpaw models parameters ollama
qwenpaw models parameters ollama '{"temperature":0.6,"top_p":0.9,"top_k":20,"max_tokens":1024}'
qwenpaw models parameters ollama '{"top_k":null}'
```

### Check a profile

Use **Settings → Local profile → Run local checks** or `qwenpaw doctor [--chat CHAT_ID] [--json]`. Add `--profile PATH` and `--agent ID` to check a different profile or agent. The CLI inspects a profile without starting the host, creating directories or repairing data. It returns exit code 1 for errors. Warnings and skipped checks appear separately. A database with active writes can require a temporary private snapshot.

The [local checks](src/QwenPaw.Diagnostics/README.md) include storage, model settings, workspace, skills, schedules, connections and Scroll recovery. They never sign in or request a live model response. Use **Test model** separately to verify an actual provider.

### Test a model

Open **Models → Test model** for the selected provider. A short text request checks basic availability. Optional probes check the exact arguments of a synthetic tool call, the color of a small image or a short silent video, and a requested JSON object. These checks use the configured account and can consume its allowance. Codex uses the current CLI login. Checks have no chat history, workspace access, external tools or fallback provider. The result shows first output, elapsed time and reported token counts without creating conversations or saving raw responses.

```sh
qwenpaw models test codex --all
qwenpaw models test qwenpaw-local --tools --structured --timeout 180
qwenpaw models test <gemini-provider-id> --video
```

Both `--video` and `--all` request the video check. Only the native Gemini adapter can send the MP4. Other adapters report video as unsupported without a video request. The text baseline still runs.

Each selected check has its own timeout in seconds. A failed or ambiguous response can leave support unknown. The local Flash adapter sends text only, so image checks and Visual Compact skip it. The JSON check measures a single requested answer and does not guarantee schema enforcement. See [check definitions](src/QwenPaw.ModelChecks/README.md).

### Interactive sign-in

Codex uses the login of the installed Codex CLI. OpenRouter and HTTP MCP servers have a separate **Sign in** action. Configure the provider or server first. For MCP, leave the bearer variable empty and choose the client ID or opt into registration with the trusted server. Connecting to a tool server remains a separate action.

By default, the desktop keeps credentials in memory. The profile keeps the selected login method and public client metadata. Sign in again after closing the app or choose **Sign out** to return to the environment variable. The native CLI and persistent desktop sessions require `QWENPAW_OAUTH_KEY` for saved logins. Supply 32 random bytes in Base64 from a private secret store and keep the key outside the profile. The encrypted token files under `oauth/` are excluded from profile exports. Removing a local login does not revoke a grant at its issuer.

```sh
dotnet run --project src/QwenPaw.Cli -- auth model openrouter login
dotnet run --project src/QwenPaw.Cli -- auth model openrouter status
dotnet run --project src/QwenPaw.Cli -- auth mcp example login --client example-client
dotnet run --project src/QwenPaw.Cli -- auth mcp example logout
```

For another compatible public client, supply `auth model <id> login --config <file>` with trusted server metadata. Add `--device` when the service supports device authorization. Credentials are scoped to the source, endpoint and agent. [Authorization](src/QwenPaw.Authorization/README.md) describes the supported flows and trust checks.

### MCP resources and prompts

Open **Connections → MCP servers**, check the program or endpoint and choose **Connect** for this session. Servers that advertise [resources or prompts](src/QwenPaw.Mcp/README.md) show corresponding buttons. Select an item and review its exact URI or input fields before fetching. Returned roles, links and text remain in a local preview. Copying content is a separate action.

Each CLI command connects only after `--trust` and discovers the current server catalog before reading. Choose a trusted program or endpoint first. Arguments are sent to the server.

```sh
qwenpaw mcp resources example --trust
qwenpaw mcp read example 'notes://project/review' --trust
qwenpaw mcp prompts example --trust
qwenpaw mcp prompt example summarize '{"topic":"Review"}' --trust
```

### Semantic search and audio

In **Models → Embeddings**, choose a backend and vector size. **Test connection** sends a short sample. Saving enables semantic retrieval in the selected agent’s memory. Searches can send the query and note passages to that endpoint. Model-initiated searches require approval. Turn embeddings off for local keyword search.

In **Models → Voice**, choose a local Whisper executable with a model file or an OpenAI-compatible transcription endpoint. The audio button in chat opens a recording and puts the transcript in an editable draft. A remote upload needs confirmation. The CLI writes the transcript to stdout. See the [media guide](src/QwenPaw.Media/README.md).

For [live voice input](src/QwenPaw.Media/Microphone.md), open a local chat and select the microphone. **Start recording** uses the default input device for up to one minute. After stopping, choose **Transcribe** for local Whisper or review the destination and choose **Upload and transcribe** for a configured service. **Discard** closes the recorder. Only the resulting text goes into your draft. Sending it remains a separate action.

### Workspace media and received files

Enable [media tools](src/QwenPaw.MediaTools/README.md) under **Workspace → Security**. Every request shows the exact relative path for your approval. The workspace read rules still apply. The model cannot specify a recipient or a destination path.

Use `view_image`, `view_audio` and `view_video` to inspect a file up to 2 MiB. The active model needs to support its format. The managed text-only model receives metadata. If you have configured local Whisper, it transcribes audio before the model sees it. A remote transcription profile is never used by this tool. Scroll keeps the original evidence with its tool call. Sending archived media again requires approval.

Use `send_file_to_user` to deliver a copy up to 16 MiB to the current local conversation. Open **Received files** from the chat header to save or remove it. Only a receipt goes to the model. The copy survives changes to the workspace file. Up to 64 copies and 128 MiB are retained per chat until removed or the chat is deleted. Received copies and grants are excluded from profile exports. The chat transcript still contains tool receipts and media you approved for viewing.

```sh
qwenpaw media tools on
qwenpaw chats files <chat-id>
qwenpaw chats save <chat-id> <file-id> ./copy.png
qwenpaw chats forget-file <chat-id> <file-id> --confirm
qwenpaw media tools off
```

### Scroll

The application owns the agent loop. Before every model step it selects a window from the committed SQLite transcript and the active tool catalog. This keeps compaction, approvals, cancellation and recovery independent of the model protocol. Scroll is enabled by default for agents with tools and `recall_history` available.

Use `/context`, `/compact [focus]`, `/compact_str`, `/history [words]`, `/message <seq>` and `/usage` while chatting. You can also use the CLI with a chat ID, which is printed on the error stream when a chat starts.

```sh
dotnet run --project src/QwenPaw.Cli -- chats list
dotnet run --project src/QwenPaw.Cli -- context <chat-id> --json
dotnet run --project src/QwenPaw.Cli -- compact <chat-id> "Keep the deployment decision"
dotnet run --project src/QwenPaw.Cli -- history <chat-id> search deployment
dotnet run --project src/QwenPaw.Cli -- history <chat-id> search --on 2026-03-01 --kind tool_result --json
dotnet run --project src/QwenPaw.Cli -- history <chat-id> expand 1 12
dotnet run --project src/QwenPaw.Cli -- scroll budget 0.8 0.1
dotnet run --project src/QwenPaw.Cli -- scroll retention 30
```

The default trigger is 80% of estimated model context. Scroll pre-trims old tool output, preserves complete recent turns, indexes older ranges, and can request a continuation summary from the active model. The original messages stay available. Summary generation is an additional model request. Use `scroll summaries off` to disable it. The estimate uses the upstream Qwen tokenizer and approximate protocol and media overhead. Precise counts vary by model. The recall tool supports sessions, search, sequence expansion, tool output, date calculations and cursor-based pagination. See the [Scroll guide](src/QwenPaw.Scroll/README.md) for the pressure pipeline, agent boundaries, and the optional `recall_history_sql` tool. **Analyze history** runs read-only SQLite on an in-memory projection, including turn-local scratch results. No Python evaluator is required.

Open **Context → Token breakdown** to see how much of the selected model’s budget the saved conversation uses. It includes the latest completed reply, tool previews and the archive index and summary. Drafts, instructions, workspace context and tool definitions depend on the next request, so the estimate excludes them. The previous Scroll input estimate appears separately when it used the same model and budget.

In **Context → Recall → Filters**, narrow a search by date, session or message type. **Sessions** shows the IDs and retained sequence ranges. Enter a session ID and choose **Read session** for chronological replay or **Agent counts** for totals in the chosen scope. For repeated tool call IDs, enter the result sequence from the transcript and select **Tool**. Editing filters cancels a running lookup and discards the old page cursor.

To recover the end of long files and command output, turn on **Models → Context → Scroll limits → Keep longer file and command results in chat history** or run `scroll long-results on`. This is off by default. Local, interactive Scroll turns can then store up to 1,000,000 characters for each direct `read_file` or `execute_shell_command` result. Long results are previewed in the model window. Expand the tool in chat to save the captured text, or use `history <chat> tool <call-id>` to page through it. Chat exports and backups can contain private text.

**Models → Context → Recall access** limits Scroll history searches, expansions, tool results and SQL queries to a rolling number of days. Set `scroll retention 0` for unlimited recall, the native default. Cross-agent recall uses the shorter applicable period. The limit preserves your transcript, the live context, prior summaries and any information already shared. You can still find older messages with **Find in chat**.

By default the active model summarizes earlier turns. Select another configured model under **Models → Context** or with `scroll summary-model <provider-id>`. This sends older excerpts to the selected provider. Use `scroll summary-model auto` to return to the active chat model.

[Visual Compact](src/QwenPaw.Visual/README.md) is optional. In **Models → Context**, choose **Test and enable** to check the selected model with a generated image. Desktop enablement lasts for this session and requires **Tools on** and Scroll. The CLI equivalent is `chat --visual low`. When older turns would be cheaper as images, the runtime renders them after Scroll. The app preserves the original rows for exact recall. Lower density makes reading easier. Savings are estimates and models can misread images.

### Optional decision model

In **Models → Context → Decision model**, expand **Piccolo settings**. You can install the [managed Piccolo 4B model](src/QwenPaw.Local/README.md) and its CPU or Metal runtime, or connect an existing [local decision service](src/QwenPaw.Decisions/README.md) with a `/v1/systemone` endpoint. Piccolo is separate from the chat provider. Both uses start disabled.

```sh
qwenpaw decision show
qwenpaw decision install    # Optional download of about 2.74 GB
qwenpaw decision managed    # Select for this agent
qwenpaw decision test       # Time a synthetic request without opening a file
```

The first request verifies the files and starts a private, authenticated loopback process. The desktop reuses it until you unload Piccolo or exit. The CLI closes it on exit. To reuse downloaded assets in place, set both `QWENPAW_PICCOLO_SERVER` and `QWENPAW_PICCOLO_GGUF` to absolute file paths. The executable, its complete bundle and the weights still have to match the pinned release. For a service you manage, use `decision configure <loopback-url> <model> [--key-variable NAME]`. Selecting a service resets both switches.

- `decision compaction on` lets Scroll shorten selected older tool results in the model input. The original evidence stays available for recall.
- `decision review on` lets the service request additional approval for a tool. An existing approval requirement always takes precedence.
- `decision timeouts 7 30` sets the review and compaction timeouts in seconds. Each accepts up to 300. The managed defaults are 300 seconds each. CPU inference can take minutes per review.
- `decision show` inspects the active agent’s settings. `decision clear` removes them.

### Chat commands and checkpoints

Use `/model list`, `/model provider-id`, `/model info` and `/model reset` to choose a configured model for just the current conversation. `/status`, `/skills`, `/tools` and `/auto_memory_status` inspect the local profile.

Use `qwenpaw chats model <chat-id> <provider-id>` to pin an idle chat to one model without sending a message. The desktop model picker and `chat --provider` use the same override. Pinned chats skip the agent’s fallback provider. Use `qwenpaw chats model <chat-id> --default` or `/model reset` to follow the agent’s model and fallback settings again.

Use `/[file_reader]` for the local skill description and source. Add an instruction, such as `/file_reader Check the attached report`, to load the reviewed skill before the first model step. Brackets also work for names that overlap commands. Enter `//` to send a literal leading slash. In the desktop app, **Task mode → Choose a skill → Use in chat** adds the command to your draft without sending. Direct invocation needs **Tools on** and a local chat. It uses the same workspace guard, approval rules and tool budget as `read_skill`. Scroll keeps both the original request and the paired result. Editing a custom skill invalidates its review.

For a self-contained request, check **Skill only** above the desktop composer after selecting a skill. In the CLI, run `qwenpaw chat --skill-only "/[audit] Check these totals..."`. This reads the one enabled skill through the normal permission check and gives the model the instructions, recent chat and attachments. It omits tool definitions, automatic workspace context, memory capture and Scroll processing for that turn. It still saves the original chat and the read receipt. Leave this option off if the task needs file access, history recall or another tool.

`/new` writes eligible messages to memory and starts a fresh chat. The previous chat remains in the sidebar. `/clear --confirm` permanently removes this chat's messages, Scroll state, app links and loop history. Usage, prior notes, explicit exports and workspace files remain. The desktop asks for confirmation on `/clear`. In the terminal UI plain `/clear` starts a new conversation and keeps the previous one available via `/resume`.

`/dump_history` creates a private plaintext debug export under the profile’s `history-exports` folder. This file may include sensitive text, original attachments and tool output. `/load_history` previews replacement from this conversation's last export and prints a confirmation command bound to the exact file digest. Modified exports and other conversations’ dumps are rejected. The size limit is 32 MiB. Use a profile export for larger sessions.

**Workspace → Checkpoints** shows snapshots, automatic capture settings, cleanup previews and restore actions. A saved chat position references a message in the original conversation. **Reopen chat** forks through that message. Clearing or deleting the source history removes that ability. **Compare files** previews the workspace changes and lets you choose individual paths. Restoring files creates a separate recovery snapshot.

```sh
qwenpaw checkpoints auto on
qwenpaw checkpoints save --chat CHAT_ID "Before changes"
qwenpaw checkpoints timeline
qwenpaw checkpoints reopen "Before changes"
qwenpaw checkpoints restore "Before changes"
qwenpaw checkpoints gc
```

The [checkpoint service](src/QwenPaw.Checkpoints/README.md) keeps self-contained ZIP files per agent. Automatic checkpoints run after a successful interactive response. Named checkpoints survive cleanup. To delete files while restoring, review the diff and use `restore ID --confirm --allow-deletes PATH...`. The `gc` and `reset` commands print preview tokens. Apply only the reviewed plan with `--confirm TOKEN`. Use `/checkpoint` for chat commands.

Deleting a chat permanently removes its Scroll history, Advisor transcript and proactive subscription. Removing an agent also pauses its schedules, disconnects its MCP and browser sessions and revokes its local plugin grants. Workspace files, explicit exports and paused schedules remain on disk. A reused agent ID points to the same workspace.

### Persona and memory

Open **Workspace → Persona** to choose, preview and reorder the Markdown files that define an agent. The default order is `AGENTS.md`, `SOUL.md`, then `PROFILE.md`. Changes take effect on the next turn. Automatic loading of long-term memory and matching notes is off by default. You can still ask the agent to search memory. Enabling onboarding adds the setup guide. Switch onboarding off when finished.

```sh
qwenpaw persona list
qwenpaw persona files PROFILE.md SOUL.md AGENTS.md
qwenpaw persona language ru
qwenpaw persona memory on
qwenpaw persona preview
```

The English, Chinese and Russian templates are bundled. Language changes preserve your edits. See [persona behavior](src/QwenPaw.Workspace/PERSONA.md).

### Optional PowerContext memory

Select **Workspace → Memory → Connect PowerContext** for a separately operated [PowerContext service](src/QwenPaw.PowerContext/README.md). Local Markdown is the default. Choose a trusted HTTPS server or loopback HTTP address and, if needed, a bearer token environment variable. The profile stores the variable name. An empty scope isolates each installation and agent. An explicit shared scope can let other agents read the same memories.

```sh
qwenpaw memory powercontext configure http://127.0.0.1:8000
qwenpaw memory powercontext test
qwenpaw memory powercontext recall on
qwenpaw memory powercontext persist on
qwenpaw memory powercontext show
qwenpaw memory powercontext clear
```

Saving the CLI configuration starts with both automatic operations off. **Test** sends a fixed query. The two model tools always need approval. Automatic recall sends the current prompt before a turn. Automatic persistence sends bounded user and answer text after a successful turn. Enable either only if you intend to share that data. Changing the server, scope or credential variable in the desktop resets automatic consent. PowerContext applies to local interactive chats with full tool access. It replaces automatic local capture there. Your Markdown notes and manual memory commands stay available. Disconnecting leaves remote data in place. Profile transfers omit this connection.

### ADBPG and OpenViking memory

Choose **Workspace → Memory → Connect ADBPG** or **Connect OpenViking** for a [remote memory service](src/QwenPaw.RemoteMemory/README.md). Use a dedicated API key environment variable. Only one remote service can be active per agent, including PowerContext. To switch in the desktop, choose **Use local memory** first. CLI configuration replaces the previous connection and starts with both automatic operations off.

```sh
qwenpaw memory backend configure adbpg https://memory.example.org --key-variable ADBPG_API_KEY
qwenpaw memory backend test
qwenpaw memory backend recall on
qwenpaw memory backend persist on
qwenpaw memory backend show
qwenpaw memory backend clear
qwenpaw memory backend configure openviking http://127.0.0.1:1933 --key-variable OPENVIKING_API_KEY --commit every-turn
```

In full local chat, automatic recall sends the current prompt. After a successful turn, automatic saving sends the user prompt to ADBPG or both the prompt and visible answer to OpenViking. The model’s search tool requires approval. Changing the connection cancels outstanding search approvals. A missing credential leaves local chat available. Check `/auto_memory_status` for problems.

Keep isolation enabled unless sharing is intentional. ADBPG uses the agent and installation as filters. OpenViking searches the entire authenticated user’s memory. Use a separate tenant user for each agent and installation. Disconnecting leaves server data intact. Transfers exclude connections, local receipts and credentials.

### Proactive suggestions

In **Schedules → Proactive** or with `/proactive on`, opt a local chat into a [tool-free inbox follow-up](src/QwenPaw.Proactive/README.md) after 30 idle minutes. Use `/proactive 15` to change the delay to 15 minutes or `/proactive off` to stop. The desktop or `serve` checks due chats while running. The check can consume tokens on the chat’s model. It uses recent chat text without screen capture and never sends an external message. A new user turn is needed before another suggestion.

From the terminal, use `proactive <chat-id> status` to see the due time and `proactive <chat-id> check` to check eligibility immediately.

### Time zone

Choose **Schedules → Time zone** to preview a profile clock. It follows the system until you select an IANA zone. All agents use this default for `get_current_time` and new schedules. For a single clock reading pass `timezone_name` to the tool. A model request to change the profile clock with `set_user_timezone` requires interactive owner approval.

```sh
qwenpaw timezone
qwenpaw timezone set Asia/Shanghai
qwenpaw cron add "Weekly report" "0 9 * * mon" - "Prepare this week’s notes"
qwenpaw timezone reset
```

A dash selects the current profile zone for a new cron job. The saved schedule keeps that zone after reset. A one-time ISO timestamp without an offset uses the profile clock. Supply an explicit offset for the repeated hour when daylight saving ends. Day repeats are elapsed 24-hour intervals. Use cron for the same local hour across daylight saving changes.

### Heartbeat

Open **Schedules → Heartbeat** to edit the agent’s `HEARTBEAT.md` and choose an interval such as `2h30m` or a five-field cron expression. Empty and comment-only checklists skip model calls. Time windows use the selected time zone and can cross midnight. Automatic checks start disabled. To keep them running, leave the desktop open or use `cron serve`.

The **Main** destination keeps results in a dedicated local chat. **Inbox** also records a trace and inbox event. **Last** can post automatically to the latest recipient on a connected channel in this process. It runs without workspace tools and keeps replies local if no channel is connected. Review the checklist for private content before using this destination.

```sh
dotnet run --project src/QwenPaw.Cli -- heartbeat show
dotnet run --project src/QwenPaw.Cli -- heartbeat set 2h30m --target inbox --timezone Europe/Warsaw --start 08:00 --end 20:00
dotnet run --project src/QwenPaw.Cli -- heartbeat run
dotnet run --project src/QwenPaw.Cli -- heartbeat on
```

### Memory evolution

Open **Workspace → Memory → Auto-Dream** to convert daily notes into topics with source links. Local rules are the default. Choose model suggestions to send notes and possible matches to the agent’s provider. Run `memory dream <yyyy-MM-dd>` in the CLI and add `--model` for model suggestions. Use `memory evidence <digest-path>` to inspect supporting revisions and `memory topics wiki <query>` for category-specific retrieval.

### Memory schedules and public resources

In **Schedules → Memory tasks**, configure an independent cron schedule for Auto-Dream, Daily Paper or Auto Fin. The desktop saves new schedules paused unless enabled. Run a saved job once, pause or resume it, or remove the schedule and keep the notes. The scheduler must be running. Results appear in the inbox.

```sh
qwenpaw memory schedule dream set '0 2 * * *' --timezone UTC --paused
qwenpaw memory schedule dream run
qwenpaw memory schedule dream history
qwenpaw memory schedule dream on
qwenpaw memory schedule papers set '20 8 * * 1-5' --topics 'energy, rail' --paused
qwenpaw memory schedule finance set '30 17 * * 1-5' --hours 8 --paused
```

[Auto Resource](src/QwenPaw.Memory/AUTO-RESOURCE.md) also supports one-time imports in **Workspace → Memory**. `memory resources papers` fetches public Hugging Face rankings and up to three arXiv PDFs. `memory resources finance` reads CLS news and creates a report dated in Shanghai. Both write local notes. You can inspect their source receipts offline with `memory resources evidence <note-path>`. Treat imported text as untrusted. The optional `--model` setting sends excerpts to the agent’s selected provider. Auto-Dream uses local notes, and never needs a download.

### Workspace protection

In [**Workspace → Tools**](src/QwenPaw.Host/ToolCatalog.md), search the selected agent’s built-in tools and enable or disable individual IDs. Bulk actions affect every built-in, including tools hidden by a search. Independent settings such as shell access and approval requirements remain in effect. Disabling a tool also blocks pending calls when the owner responds to the approval dialog. Already running actions can still finish.

```sh
qwenpaw tools list file
qwenpaw tools disable write_file
qwenpaw tools enable write_file
```

Open **Workspace → Security** to protect files, block tools or add rules for specific arguments. The preflight check blocks denied requests before they reach the approval dialog. Every permitted write and shell command still requires approval. Protected path rules also apply to workspace editors, search and automatic memory. Local applications and external tools such as MCP servers have their own permissions.

**Require an isolated shell** uses Bubblewrap on supported Linux machines. The command sees a read-only snapshot of permitted workspace files, temporary storage and no network. If isolation is unavailable, commands are refused. Leave shell access off when you do not need it. Run the following in the CLI for the selected agent.

```sh
dotnet run --project src/QwenPaw.Cli -- guard test
dotnet run --project src/QwenPaw.Cli -- guard isolation on
dotnet run --project src/QwenPaw.Cli -- guard show
```

Use `guard apply <policy.json>` to replace the agent’s policy with a reviewed file in the format printed by `guard show`. Inspect the current [tool and path rules](src/QwenPaw.Workspace/README.md) before granting shell access.

### Private tool variables

In **Workspace → Variables**, add a value for the selected agent. Set `QWENPAW_VARIABLES_KEY` to 32 random bytes in Base64 from an external secret store before launching the app. Keep a separate backup of this key. Losing it makes the encrypted [variable store](src/QwenPaw.Variables/README.md) unreadable. Profile transfers omit both the vault and the agent’s vault identity.

```sh
qwenpaw env status
qwenpaw env set PAW_SAMPLE
qwenpaw env list
qwenpaw env shell allow PAW_SAMPLE
qwenpaw env shell clear
qwenpaw env delete PAW_SAMPLE
```

Enter the value at the masked prompt or pipe one line from a secret manager with `env set NAME --stdin`. The list shows names only. **Shell access** replaces the selection for future approved commands in local chat. Each approval lists all selected names. If a value or the selection changes during review, the command must be reviewed again. Only grant access to trusted code. Children can read the values and output filtering cannot prevent intentional disclosure.

To supply a private search key, select the provider under **Connections → Web tools** and enable **Use this agent’s private search key**. For example, save `TAVILY_API_KEY`, then use `web search on Tavily` and `web key profile`. Return to the regular environment with `web key environment`. Changing providers clears the private selection. Search needs no shell access.

### Teams, Creator and mailbox

In **Agents**, enable [team tools](src/QwenPaw.Teams/README.md) to let an agent request a teammate or a short-lived worker. Use **Inbox** to inspect and cancel work. A worker’s tool list only limits the permissions it inherits. The CLI accepts `team <chat> ask <agent> <prompt>` and `team <chat> spawn --tools get_token_usage <prompt>`.

In [Creator](src/QwenPaw.Creator/README.md), import source files, write a script, assemble a timeline and link the project to one of your chats. Check the asset selection before authorizing a read. Review proposed edits before keeping them. Export a project bundle to retain a separate copy. Video export requires FFmpeg and FFprobe.

Use **Creator → Assets → Generate media** for [GPT Image 2, Qwen-Image and Wan 2.7](src/QwenPaw.Creative/README.md). Select individual images in upload order to edit or animate them. This choice is independent of the files selected for a linked chat. Review the exact server, model, input images and prompt before you submit. A request can incur provider charges. Canceling the local wait may leave a remote job running. Wan requires a trusted local FFmpeg executable and saves silent video. The provider may still process and bill for an audio-bearing source.

```sh
qwenpaw creator generate <project> gpt --key-variable OPENAI_API_KEY --prompt "A mountain observatory at dusk"
qwenpaw creator generate <project> qwen --key-variable DASHSCOPE_API_KEY --images <asset-id> --prompt "Change the sky to dawn"
qwenpaw creator generate <project> wan-frames --key-variable DASHSCOPE_API_KEY --images <first-id>,<last-id> --prompt "A slow sunrise" --ffmpeg <absolute-path>
```

These commands validate a preview offline. After checking it, repeat the same command with `--confirm <sha256>` using the returned digest. Choose `wan-text` for text alone or `wan-reference` for one to five images. Results are imported together. New assets stay private until selected. A provider key stays in the named environment variable. Codex login cannot supply an image or video provider key.

In **Connections → Mailbox**, configure a [personal mailbox](src/QwenPaw.Mailbox/README.md) with an address and the name of an environment variable that holds the app password. Saving settings never connects. **Check inbox** records a starting point on first use, then checks for new messages. Use `mailbox watch` to monitor continuously while the CLI is running. Review held senders in Connections. Approved previews appear in Inbox without changing mail read flags. Mail tools are opt-in and each request requires approval.

### Native apps

Open **Coding → Select folder** to choose a trusted project. **Project files** opens the local editor independently of Git. Browse folders, filter file names and work in up to twelve tabs. Text files up to 1 MiB retain their encoding and line endings. Ctrl+S saves, Ctrl+W closes the current tab and Ctrl+N creates a file in the open folder. Use Command on macOS. If another application changed the file, the editor keeps your unsaved text so you can copy it before reloading. Selecting a project here grants no new tools to a model.

**Coding → Terminal** opens the [project terminal](src/QwenPaw.Terminal/README.md) on Linux and Windows. Check the starting directory and choose **Start shell** to run commands as your OS account. The selected directory is the starting location. Commands have your ordinary file and network access. Chat tools, the Hub and remote clients have no access to the terminal. Closing the window ends the session.

**Apps → Board** manages one Kanban board across your agents. Create a card, assign an agent and choose **Run now**. Results enter Review until you accept them. Each attempt has its own conversation, approval requests and history. Automatic dispatch is opt-in for the current host and starts due cards in To do. A crash, failed run or import holds affected tasks for review. See [Kanban](src/QwenPaw.Kanban/README.md).

**Apps → Data** imports CSV files or selected SQLite tables into private snapshots. Use read-only SQL, inspect saved results and export CSV, JSON, Markdown or SVG charts. Link selected dataset revisions to a local chat to offer the data tools. Every model call to a data tool requests approval. Replacing a snapshot requires a new selection. The original source path stays outside the model’s tool interface.

Choose **Chart** on a saved result with up to 100 rows. Pick a label column and a different numeric column, then switch between bars and lines. Point at a value or focus the chart and use the arrow keys, Home and End. **Save SVG** exports the selected series. Changing the view or columns leaves the original query and snapshot untouched.

![Bar chart of a three-row sales query in the native desktop](images/chart.png)

**Apps → Documents** creates and previews PDF, DOCX, PPTX and XLSX files inside an agent workspace. Attaching a document to a chat extracts up to 48,000 characters locally from up to 16 MiB. Extracted text, including a truncation notice when needed, becomes part of that conversation. Use `chat --native-pdf --attach report.pdf` with a PDF-capable provider for an original PDF up to 2 MiB. Scanned pages require separate OCR. See [document formats and limits](src/QwenPaw.Documents/README.md).

```sh
qwenpaw board add "Check inventory" "Report the quantities in stock"
qwenpaw board assign CARD_ID default
qwenpaw board run CARD_ID
qwenpaw board result CARD_ID
qwenpaw board move CARD_ID done
qwenpaw data csv stock ./stock.csv
qwenpaw data query stock 'SELECT * FROM records LIMIT 10'
qwenpaw data export stock RESULT_ID bar stock.svg category quantity
qwenpaw documents create report.docx "Stock report" "Inventory checked."
qwenpaw documents read report.docx
```

Use **Settings → View report** to review usage by model and purpose for dates in the profile time zone. The CLI accepts `usage report --purpose scroll` or `usage report --from YYYY-MM-DD --to YYYY-MM-DD` with inclusive UTC dates. Add `--timezone -` for the profile clock or `--timezone Europe/Warsaw` for a specific zone. A fallback or separate Scroll model has its own entry. Counts reflect what the provider reports, including cache reads. See [usage accounting](src/QwenPaw.Storage/USAGE.md).

In an interactive owner chat with full tools, `get_token_usage` accepts `days` from 1 to 365, `provider_id`, `model_name` and an explicit `scope` of `agent` or `chat`. The default filtered report covers the last 30 calendar days of this chat in the profile time zone. Totals include all matching dates and models. The breakdown shows the eight busiest provider and model pairs and the seven most recent reported dates. An empty request always returns this chat’s lifetime input and output totals.

For activity over time, open **Manage agents → Statistics** on an agent. The chart switches between messages, calls and tools, and tokens. Use the arrow keys to inspect individual days. **Compare all agents** shows combined profile counts. Message text and attachment data stay out of the report.

```sh
qwenpaw --agent default stats --from 2026-12-01 --to 2026-12-31
qwenpaw stats --all-agents-trend
```

The [statistics report](src/QwenPaw.Storage/AgentStats.md) covers up to 365 inclusive UTC days, including archived chats. The default range starts 30 days before today. Model calls count reported usage slices. A provider that reports no usage can be missing from those counts.

### Channel delivery receipts

Open **Connections → Channels → Delivery receipts** to review replies from this agent’s channel listeners. Filter by platform or **Needs review only**. An interrupted send can leave the outcome uncertain even if the message reached its destination. Check the original channel and choose **Record verification** to save a local note. Reviewing a delivery preserves the recorded outcome and duplicate protection. It sends nothing.

```sh
qwenpaw receipts list --unresolved
qwenpaw receipts list --channel telegram --limit 20 --offset 0
qwenpaw receipts show <id>
qwenpaw receipts resolve <id> --confirm
```

The last command reads one line of text from standard input. Omit credentials and message bodies. The receipt contains local chat and run references. A channel acknowledgement confirms that the adapter accepted a send. It does not confirm that a recipient read the reply.

### Sharing a skill

Open **Skills → Shared pool** to create a skill, import a local Markdown or ZIP file, or copy a packaged English or Chinese skill. **Copy to pool** on the Installed tab adds a skill from the active agent. Review the instructions and scanner report before saving. Choose **Distribute** and select the agents that should receive a copy. Review the proposed changes for each workspace. Installed and updated copies stay disabled until you enable them under **Installed**.

```sh
qwenpaw skills pool save ./SKILL.md
qwenpaw skills pool save ./SKILL.md --apply <review-fingerprint>
qwenpaw skills pool sync invoices editor analyst
qwenpaw skills pool sync invoices editor analyst --apply <distribution-fingerprint>
qwenpaw skills pool list
qwenpaw skills pool show invoices
qwenpaw skills pool history invoices
```

For changes to an existing pool entry, use `--replace <current-revision>` during both preview and apply. Use `upload <installed-skill>`, `builtins [en|zh]`, `builtin <name> [en|zh]`, `rollback <name> <revision>` or `remove <name>` under `skills pool`. Each change requires its own preview and `--apply`. Removing a pool entry leaves existing agent copies in place. A full profile export includes the disabled [shared pool](src/QwenPaw.Market/SkillPool.md) and its revision history. An export of selected agents omits the pool. After restore, review a fresh distribution plan before sharing a revision with an agent.

### Data and integrations

Use **Connections → Mobile** or `mobile status` for the optional [Platform enrollment and mobile chat relay](RemoteAccess.md). A connection shares one dedicated text chat with tools off. Phone sign-in gives access to your full Platform account. Live cloud compatibility is unverified.

- **Connections → Team Hub** opens a separate [member window](src/QwenPaw.HubClient/README.md) for sign-in, invitations, usage, runtime controls and chat. The [Team Hub](Hub.md) serves authenticated profiles over loopback. Supply a trusted local OpenAI-compatible endpoint for text inference. Users share the service's OS account. The Hub starts in offline status mode by default.
- [Selective exports](src/QwenPaw.Portability/README.md) let you move one or more agents with `profile export-agents archive.zip default`. Review the archive report for excluded data and the restrictions on untrusted imports.
- [Storage and migration](src/QwenPaw.Storage/README.md) covers chat import from an upstream agent directory, interrupted runs and SQLite backups. Use `import <upstream-workspace>` after selecting the destination agent. The `backup` and `restore` commands transfer the conversation database only.
- [Profile transfer](src/QwenPaw.Portability/README.md) covers full exports, verification and restore to a fresh folder. In **Settings**, choose **Import a QwenPaw workspace** to review an upstream data directory before copying it. Each agent’s preview includes any compatible Scroll settings from its agent file or the upstream defaults. Review trigger and reserve percentages, summary behavior and the recall period. The CLI equivalent is `profile preview <source>` followed by `profile migrate <source> <new-directory> <reviewed-fingerprint>`.
- [Resuming a trusted Scroll checkpoint](src/QwenPaw.Portability/README.md#resume-saved-scroll-context) is optional. In Settings, enable **Resume saved Scroll context on the next import** before choosing a workspace, or add `--resume-scroll` to both migration commands. Eligible current transcripts and legacy histories recover their reviewed summary and live messages. If the checkpoint cannot be verified, the full visible conversation stays live.
- [Agent Client Protocol](src/QwenPaw.Acp/README.md) runs over stdio with `acp serve`. Use `acp run` only with a trusted executable.
- [Local tool plugins](src/QwenPaw.Plugins/README.md) require trust for a specific package revision and a separate grant for each tool. Python SDK plugins require a native adapter.
- [Workspace](src/QwenPaw.Workspace/README.md), [memory](src/QwenPaw.Memory/README.md) and [skills](src/QwenPaw.Market/README.md) explain file guards, linked notes, opt-in capture and skill review. Shell access starts disabled. The host shell runs with your OS permissions unless required isolation is enabled.
- Use **Skills → Scan** to review installed instructions or run `skills scan <name>`. The package scanner embeds all 42 upstream signatures. Updates and removal keep up to five private revisions in the workspace. Review `skills history <name>` and `skills rollback <name> <revision>`, then repeat with `--confirm <sha256>` to restore a reviewed revision in the disabled state.
- [Scheduled tasks, MCP, channels and checkpoints](Integrations.md) describes the independent native adapters. Only one scheduler can own a profile at a time. Use `cron serve` or `serve` to process due jobs. Scheduled runs deny requests that need interactive approval. A stored MCP server must be explicitly trusted on connection.
- [Inbox and background tasks](src/QwenPaw.Inbox/README.md) documents task ownership, artifacts and trace retention.
- [Coding projects](src/QwenPaw.Coding/README.md) use the local Git executable. [Web search and page retrieval](src/QwenPaw.Web/README.md) are disabled by default.
- [Browser automation](src/QwenPaw.Browser/README.md) uses an isolated Chromium profile for each chat. In **Connections → Browser**, choose a trusted executable and exact permitted origins. A grant lasts for this app session and every model action still needs approval. In the interactive CLI, repeat `--browser-origin https://example.org` for each origin on the `chat` command. Use `--show-browser` for handoffs, `/browser-resume` after your manual step and `/browser-close` to discard the chat’s browser.
- Configure Telegram, Slack, Discord, Matrix, Mattermost, OneBot v11, DingTalk, Feishu/Lark, QQ Bot, WeCom, [MQTT, WeChat Personal, Yuanbao or XiaoYi](Channels.md) under **Connections → Channels**. Enter exact sender and conversation IDs. A running listener sends replies automatically using a chat isolated from workspace tools. Run `channels list` for credential names. Use `channels configure <name> <senders> <conversations>` with comma-separated IDs. Matrix needs `--server` and `--bot-id`, Mattermost needs `--server` and OneBot needs `--bot-id` with an optional `--port`. Use `--lark` for the Lark service on the Feishu adapter. Start an authorized connection with `channels listen <name>`.
- [Azure Bot, iMessage, Twilio Voice and SIP](Telephony.md) share the channel picker and exact allowlists. Listeners bind to loopback. Azure and Twilio require a separate trusted HTTPS proxy. iMessage requires macOS and `imsg`. SIP audio is optional and requires local Whisper and eSpeak NG or an FFmpeg build with Flite.
- `serve` starts the [loopback API](src/QwenPaw.Api/README.md), [owner management routes](src/QwenPaw.ManagementApi/README.md) and scheduler. Set a private `QWENPAW_API_TOKEN` before starting it. Only health endpoints allow anonymous access. The Team Hub omits owner management routes.

## Tests

```sh
dotnet test QwenPaw.slnx -c Release -m:2
```

With both `QWENPAW_PICCOLO_*` paths set, `dotnet run --project tests/QwenPaw.Live -c Release -- managed-decision` tests the managed launcher and inference. To test a separate local Piccolo endpoint with synthetic inputs, run `dotnet run --project tests/QwenPaw.Live -c Release -- decision http://127.0.0.1:8001 <model-alias>`. Supply the key through `QWENPAW_TEST_DECISION_KEY` if needed. The test checks mandatory approvals and forces a preview so it can verify full recovery after reopening the database.

Automated tests use temporary profiles, local sockets, simulated transports, and temporary Git repositories. The managed model tests skip large optional assets when absent. The following explicit smoke tests use real models. They archive a random value, reopen the chat, require a recall tool exchange and verify the exact answer.

```sh
dotnet run --project tests/QwenPaw.Live -c Release -- codex
dotnet run --project tests/QwenPaw.Live -c Release -- codex --summary
dotnet run --project tests/QwenPaw.Live -c Release -- codex --visual
dotnet run --project tests/QwenPaw.Live -c Release -- codex --read-file
dotnet run --project tests/QwenPaw.Live -c Release -- codex --session
dotnet run --project tests/QwenPaw.Live -c Release -- codex --long-result
dotnet run --project tests/QwenPaw.Live -c Release -- codex --project
dotnet run --project tests/QwenPaw.Live -c Release -- managed --read-file
dotnet run --project tests/QwenPaw.Live -c Release -- managed --lean
dotnet run --project tests/QwenPaw.Live -c Release -- local http://127.0.0.1:8080/v1 QwenPaw-Flash-2B
```

The `--long-result` check reads a file larger than the normal workspace limit, replaces it, restarts the profile and uses a single tool replay to retrieve a random code absent from the model preview.

The `--project` check creates an isolated project and approves one read and one exact replacement in a synthetic inventory. It verifies the file bytes, line endings and the model's answer. Both `codex` and `managed` accept the option.

The `--session` check opens a new profile twice, lists sessions, then looks up a random identifier in an archived chat. It checks the model's actual session choice and excludes a scheduled task from the results.

The `--read-file` variant checks for a successful read of a randomly generated code and an exact final answer. The `--visual` variant checks native image capability and verifies an exact phrase that appears only in rendered history. The `--summary` variant fills a small context window to force automatic compaction and checks that a validated summary retains an exact random identifier. The `managed` test starts the private llama.cpp process from `QWENPAW_LLAMA_SERVER` and `QWENPAW_GGUF`, with a separate per-launch credential. The `--lean` option enables Scroll only. The last command expects an existing loopback OpenAI-compatible test endpoint.
