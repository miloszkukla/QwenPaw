# Desktop localization

The language picker is in **Settings → Appearance → Language**. The desktop stores the selected console language code in the active profile under `desktop.language`. Missing or unknown values display English. The picker supports English (`en`), Russian (`ru`), Simplified Chinese (`zh`), Japanese (`ja`), Brazilian Portuguese (`pt-BR`), Indonesian (`id`) and Vietnamese (`vi`). Region variants follow the console's language-prefix resolution.

## Add a translated label

1. Choose a catalog in this folder or create a new one. Add a string with a short semantic key in the neutral English `.resx` file and each of the six translated files. Preserve the composite placeholders, including any format specifiers. Use the existing console terminology in `console/src/locales` when the meaning matches.
2. In AXAML, use a dynamic resource with the `Loc.` prefix. For instance, `AutomationProperties.Name="{DynamicResource Loc.Chat.Message}"` follows a language switch in an already open window.
3. In C#, use `Loc.Get("Chat.Message")`. For interpolated text, pass data separately with `Loc.Format("Shell.Greeting", Agent.Name)`. The lookup types live in the `QwenPaw.Desktop` namespace. Keep identifiers, commands, route names, SQL, keyboard gestures, agent names, file paths, user content and model inputs unchanged.
4. Rebuild and run the localization tests. The .NET SDK embeds the neutral resources and creates satellite assemblies automatically. Ship the culture directories beside the desktop assembly. No additional build items, packages, online services or translation scripts are required.

The lookup discovers neutral catalogs under `QwenPaw.Desktop.Localization`. Each localized string falls back to its English value. An unknown key is displayed verbatim to make wiring errors visible. Startup installs a dictionary in the existing Avalonia application resources. The Settings selector replaces only that dictionary, refreshes the shell, and rebuilds the code-generated preferences page. It leaves numeric and date culture, agent language and the selected theme alone.

## ViewModel integration

The static labels in MainWindow, Sidebar, ChatPage, MessageView, MessageSearch, ContextPanel and ProjectEditor use the live dictionary. Settings and its usage, backup and import dialogs use the C# lookup. Labels computed in other source files require their own lookup. The `Shell` catalog supplies translations for these callers.

```csharp
public string Header => InChat ? Chat?.Name ?? Loc.Get("Navigation.NewChat") : Loc.PageTitle(Page);
public string Greeting => Loc.Format("Shell.Greeting", Agent.Name);
public string HistoryHeading => Loc.Get(ShowArchived ? "Shell.Archived" : "Shell.Recent");
public string ContextLabel => Chat == null || Context.Budget == 0
    ? Loc.Get("Shell.Context") : Loc.Format("Shell.ContextPercent", Context.Percent);
```

- In `ShellModel`, use the corresponding `Shell` keys for empty history, pin and archive commands, tool access, tooltips and move times. `Loc.PageTitle` translates the known display names and leaves unknown routes intact. Keep the actual `Page` values stable.
- Raise property changes for computed labels on the Settings refresh, including `HistoryHeading`, `EmptyHistory`, `ToolHint` and any nested message or context labels. Only the displayed strings need refreshing.
- `MessageModel` can use `Shell.You`, `Shell.Continuation`, `Shell.ToolError` and `Shell.ToolResult`. `ContextModel` can use `Shell.NoSummary`, `Shell.NoArchivedMessages`, `Shell.Usage`, `Shell.Rows`, `Shell.Shortened`, `Shell.EnableRecall`, `Shell.AutoScroll` and `Shell.AutoOff`. Leave history, tool arguments, tool results and stored summaries as supplied.
- The separate desktop pet card has keys beginning with `Shell.PetTitle` and `Shell.PetHelp`. Message search result counts, editor confirmations, validation, other notices and management pages built outside these files still need localization in their own code.

The headless tests use disposable profiles. They check all seven resource sets, fallback, format arguments, live switching, persistence, accessible labels, unchanged routing, draft and transcript contents, and separate editor and search windows.
