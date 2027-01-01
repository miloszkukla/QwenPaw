# QwenPaw terminal

Run the full-screen client from a terminal with ANSI support. The minimum size is 38 columns by 10 rows. Allow 80 columns by 24 rows for more of the transcript. Set `NO_COLOR=1` for monochrome output.

```sh
qwenpaw
qwenpaw tui
qwenpaw --profile ./sample --agent default tui --resume 3d823abf
```

The client opens a blank draft by default. A chat is created when you send the first message. `--resume` takes a chat or session ID, or a unique prefix, within the selected agent's active chats. The CLI passes its existing host to the client.

```csharp
await using var app = new PawHost(profile);
return await TerminalApp.RunAsync(app, agentId, chatId, cancellationToken);
```

Keep the host alive until the call returns. The client owns the terminal while running. It restores the previous screen, encoding and control-key handling on exit. Exit codes are 0 for normal closure, 2 for redirected input or output or a dumb terminal, and 130 for cancellation through the supplied token.

## Coding Mode

Pass a directory when launching the terminal to work in a local project.

```sh
qwenpaw .
qwenpaw tui ./sample-project --resume 3d823abf
```

In a host application, pass the optional final argument `projectDirectory` to `TerminalApp.RunAsync`. The client opens one project for this launch. Its header shows the selected directory and approval requirement. Use `/project` to see the full path and scope. To change projects, close the terminal and launch it again. Opening the same chat later without a directory starts an ordinary session. The client leaves saved project settings unchanged.

Each `project_list`, `project_read`, `project_replace` and `project_create` call needs a separate review in the terminal that started the turn. Read the directory, operation and complete model arguments before allowing it once. Declining a request or letting it expire stops further tool use until the next message. These requests stay out of the shared inbox. Tool calls and results become part of saved chat history and can reach the configured model. Review the content and the model preset before approving access.

Only idle, local owner chats with Advisor off can be resumed in Coding Mode. `/clear` and `/resume` keep the same project during this launch. History, Scroll, themes, model selection, inspection, cancellation and draft queues remain available. Use `/help` for the current command list. `/attach` explicitly stages a file from the agent workspace. Project files require a tool review. Workflows, Advisor and skill commands are unavailable. A queued draft uses the same restricted tools as a new message. A failed start pauses the queue for review.

## Controls

| Key | Action |
| --- | --- |
| Enter | Send, or queue the draft behind the current turn |
| Shift+Enter or Ctrl+J | Insert a line break when the terminal distinguishes the key |
| ↑ on an empty editor | Recall the last queued draft and its attachments |
| Arrow keys, Home, End | Move within the draft |
| Ctrl+A, Ctrl+E, Ctrl+W | Move to line start or end, or delete the previous word |
| Ctrl+U, Ctrl+K | Delete to line start or end |
| Page Up, Page Down, Ctrl+End | Read older rows, scroll forward, or follow the latest reply |
| Tab | Complete the selected slash command |
| Ctrl+I, Ctrl+T | Inspect reasoning and tool detail, or hide completed tools |
| Esc | Close a picker, deny a tool, cancel current work, or discard an idle draft |
| Ctrl+C, Ctrl+Q | Close the client and cancel the turn it started |

Queued drafts are in memory. They run in submission order, including after a cancelled turn. On a start failure, edit the last draft with ↑ or use `/retry`. Closing a viewer leaves another component's live run active.

## Standard commands

- `/help` shows local commands and shortcuts. Use `//` to send a literal leading slash.
- `/resume` shows 20 recent chats. `/resume list` shows all active chats for this agent. Type to filter or use `/resume <id-prefix>`. `/clear` starts a fresh draft and preserves the previous conversation.
- `/theme` opens the ten upstream palettes with a live preview. Type to filter, press Enter to save or Esc to close. `/theme <id, name or prompt>` uses the upstream deterministic palette selection. The chosen palette is saved per profile.
- `/model` reports the current preset. `/model list` opens configured providers. Choose a provider by ID or by its configured `provider:model` pair. `/model reset` restores the agent default for the current chat.
- `/context`, `/compact [focus]`, `/compact_str`, `/history [words]`, `/message <sequence>` and `/usage` use the shared host and Scroll history. `/cancel` interrupts a run or compaction.
- `/inspect` shows reasoning, arguments, tool results and sequence numbers. `/tools` toggles completed tool panels. `/skills` lists enabled skills.
- `/attach <workspace-relative path>` stages a file for the next message. `/detach` removes staged files. Bracketed pastes over 2,000 characters or 12 lines become staged Markdown attachments. Enter is still required. Terminal input never opens arbitrary pasted host paths.
- `/quit` closes the terminal. Use `qwenpaw chat` for ordinary command-line input.

## Tool requests and testing

Review the agent, chat, run, tool, call, request ID and arguments. Page through long requests before pressing Ctrl+Y to allow that single call. Esc or Ctrl+N denies it. The shared runtime checks the live request and expiry when delivering the decision. Tool output and model text are rendered as data, with terminal control sequences escaped. Scroll headlines remain in storage.

The terminal shares the host's provider, workspace, inbox, settings, and chat storage. It needs no external terminal server. Cross-process history is available through resume. Live streaming and approvals belong to the owning runtime.

From `dotnet/`, run `dotnet test tests/QwenPaw.Tui.Tests -c Release`. Tests use a temporary profile, scripted model events and real workspace and SQLite services. They require no model download, external account, interactive terminal or network.
