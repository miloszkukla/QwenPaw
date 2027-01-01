# Desktop localization

The language picker is in **Settings → Appearance → Language**. The desktop stores the selected console language code in the active profile under `desktop.language`. Missing or unknown values display English. The picker supports English (`en`), Russian (`ru`), Simplified Chinese (`zh`), Japanese (`ja`), Brazilian Portuguese (`pt-BR`), Indonesian (`id`) and Vietnamese (`vi`). Region variants follow the console's language-prefix resolution.

## Add a translated label

1. Choose a catalog in this folder or create a new one. Add a string with a short semantic key in the neutral English `.resx` file and each of the six translated files. Preserve the composite placeholders, including any format specifiers. Use the existing console terminology in `console/src/locales` when the meaning matches.
2. In AXAML, use a dynamic resource with the `Loc.` prefix. For instance, `AutomationProperties.Name="{DynamicResource Loc.Chat.Message}"` follows a language switch in an already open window.
3. In C#, use `Loc.Get("Chat.Message")`. For interpolated text, pass data separately with `Loc.Format("Shell.Greeting", Agent.Name)`. The lookup types live in the `QwenPaw.Desktop` namespace. Keep identifiers, commands, route names, SQL, keyboard gestures, agent names, file paths, user content and model inputs unchanged.
4. Rebuild and run the localization tests. The .NET SDK embeds the neutral resources and creates satellite assemblies automatically. Ship the culture directories beside the desktop assembly. No additional build items, packages, online services or translation scripts are required.

The lookup discovers neutral catalogs under `QwenPaw.Desktop.Localization`. Each localized string falls back to its English value. An unknown key is displayed verbatim to make wiring errors visible. Startup installs a dictionary in the existing Avalonia application resources. The Settings selector replaces only that dictionary, refreshes the shell, and rebuilds the code-generated preferences page. It leaves numeric and date culture, agent language and the selected theme alone.

## ViewModel integration

The static labels in MainWindow, Sidebar, ChatPage, MessageView, MessageSearch, ContextPanel and ProjectEditor use the live dictionary. Settings and its usage, backup and import dialogs use the C# lookup. `ShellModel` uses `Shell` for computed labels, `ChatActions` for confirmations and notices, and `ChatTools` for tool and task messages. `ShellModel.Refresh()` raises property changes after a language switch. Preserve this pattern when adding a computed display property.

```csharp
public string Header => InChat ? Chat?.Name ?? Loc.Get("Navigation.NewChat") : Loc.PageTitle(Page);
public string Greeting => Loc.Format("Shell.Greeting", Agent.Name);
public string HistoryHeading => Loc.Get(ShowArchived ? "Shell.Archived" : "Shell.Recent");
public string ContextLabel => Chat == null || Context.Budget == 0
    ? Loc.Get("Shell.Context") : Loc.Format("Shell.ContextPercent", Context.Percent);
```

The model picker changes the agent default before a chat exists. In a saved chat it sets an override for that chat. **Use agent default** appears whenever the selected chat has an explicit provider, including a provider that currently matches the agent default. The button closes the picker and calls `Host.Runtime.SetChatProvider(chat, null)` through `UseAgentDefaultCommand`. The chat then follows future changes to the agent default. The runtime guards busy chats and conflicting changes.

## Remaining coverage

- Keep provider names, model identifiers, saved chat titles and user content as supplied. Runtime status text, errors and tool output come from their original sources. Dialogs and notices use the language selected when they are created.
- `MessageModel` can use `Shell.You`, `Shell.Continuation`, `Shell.ToolError` and `Shell.ToolResult`. `ContextModel` can use `Shell.NoSummary`, `Shell.NoArchivedMessages`, `Shell.Usage`, `Shell.Rows`, `Shell.Shortened`, `Shell.EnableRecall`, `Shell.AutoScroll` and `Shell.AutoOff`. Leave history, tool arguments, tool results and stored summaries as supplied.
- The separate desktop pet card has keys beginning with `Shell.PetTitle` and `Shell.PetHelp`. Message search result counts, editor confirmations, validation, other notices and management pages built outside these files still need localization in their own code.

The headless tests use disposable profiles. They check all seven resource sets, fallback, format arguments, live switching, persistence, accessible labels, unchanged routing and commands, draft and transcript contents, provider overrides, busy and stale chats, and separate editor and search windows.
