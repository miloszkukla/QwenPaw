# Agent personas

Each `WorkspaceService` uses one agent's workspace. The host owns the settings and persists them with the agent profile. Apply them to each service instance. Do not let a model or a file in the workspace change the selection, turn on onboarding or grant itself tool access.

```csharp
var workspace = new WorkspaceService(agentRoot, allowShell: false, security);
workspace.InitializeAgentFiles("ru", includeOnboarding: false);
workspace.Persona = new WorkspacePersonaOptions(
    Files: workspace.ValidatePersonaFiles(["PROFILE.md", "SOUL.md", "AGENTS.md"]),
    HeartbeatEnabled: false,
    Onboarding: false,
    Language: "ru");
workspace.AutomaticMemory = true;
string preview = await workspace.BuildPersonaAsync(token);
string fullContext = await workspace.BuildContextAsync(query, token);
```

## Choosing files

- A null `Files` value selects `WorkspaceService.DefaultPersonaFiles`, in the upstream order `AGENTS.md`, `SOUL.md`, `PROFILE.md`. An empty list turns off those prompt files. An explicit list preserves its order. Setting `Persona` snapshots the list.
- `ListPersonaFiles()` returns readable Markdown files at the workspace root, newest first. The picker considers up to 16 MiB and returns at most 256 entries. Run the file scan on a background thread for a large workspace. Use `ValidatePersonaFiles(files)` before accepting a new selection. The result is a separate array.
- The host can restore an existing selection whose contents have changed. The service reopens every selected file on each turn and preview. Missing, protected, linked, oversized, binary and credential-bearing files are skipped. A denial for the underlying `read_file` tool also blocks its use for a persona file. An edited prompt takes effect on the next prompt build, even if its length and modification time stay the same.
- Only distinct root Markdown names are accepted, up to 32 files and 512 KiB per file. Prompt text is capped at 4,000 UTF-16 code units per file and 16,000 in total. Order determines priority when the budget is exhausted. Files use a Markdown heading with their filename and leading YAML front matter is removed.
- In `AGENTS.md`, the `<!-- heartbeat:start -->` and `<!-- heartbeat:end -->` markers surround optional heartbeat guidance. Enabling this guidance has no scheduling effect. Legacy `<!-- memory:start -->` sections are removed. A missing closing marker hides the remainder of a disabled section.

## Memory and skills

`BuildPersonaAsync` renders only the selected files and optional onboarding text. `BuildContextAsync` also provides host guidance, enabled skill descriptions and, by default, `MEMORY.md` and a bounded selection of relevant notes. Turning off `AutomaticMemory` suppresses implicit memory injection. It leaves explicit searches and an explicitly selected `MEMORY.md` available. Selecting that file with automatic retrieval enabled includes it only once. Tool permissions and approval checks stay independent of the prompt.

## Templates and onboarding

`InitializeAgentFiles()` creates missing English files and memory folders. Its language overload accepts English (`en`), Chinese (`zh`) and Russian (`ru`), including regional tags, and falls back to English. It seeds the three default files, `MEMORY.md`, `HEARTBEAT.md`, `CONTACTS.md` and `MAIL_TRIAGE.md`. For an explicit language change, call `ApplyAgentTemplates(language, includeOnboarding, replaceUnmodified: true)`. Existing files are eligible for replacement only when their bytes still match a bundled template. The return value lists created or replaced files.

To start setup, call `InitializeAgentFiles(language, includeOnboarding: true)`, then set `Persona.Onboarding` in the host's options. The next prompt includes `BOOTSTRAP.md` ahead of the normal selection. The file's presence alone never starts setup. The bundled completion instruction is adapted in the prompt to keep the file on disk. Existing file changes require approval as usual. On completion or skip, clear and persist the flag with `workspace.Persona = workspace.Persona with { Onboarding = false }`. Previews never consume the flag, remove files or update profiles. The host can scope the flag to the first interactive turn.
