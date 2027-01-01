# QwenPaw for .NET 11

This build includes the Avalonia desktop app, the qwenpaw command line and their .NET runtime. Extract the complete archive to a directory you control. Keep the application files together. These are development builds without release signing or Apple notarization.

| System | Open the desktop | Show terminal commands |
| --- | --- | --- |
| Linux | `./bin/QwenPaw.Desktop` | `./bin/qwenpaw help` |
| Windows | `bin\QwenPaw.Desktop.exe` | `.\bin\qwenpaw.exe help` |
| macOS | `QwenPaw.app` | `./QwenPaw.app/Contents/MacOS/qwenpaw help` |

You can also run the included `qwenpaw desktop` command. It launches the desktop executable in the same directory. To choose another profile, use `qwenpaw desktop --profile <directory>`. The first time you close the window you can keep the app running or quit. Change your preference under **Settings → Appearance**.

Linux needs a graphical desktop with X11 or XWayland and native dependencies including fontconfig and the system libraries used by .NET. The CLI works without a display.

## First conversation

1. Open **Models**. Download the optional Flash 2B model, select an existing Codex CLI login, or set up a compatible provider.
2. Open **New chat**, select a tool mode and send your first message. **Chat only** reduces the prompt size for a local model. **Scroll only** keeps history recall available.
3. Choose **Context** to inspect what fits into the current model window, search earlier messages and compact a long chat.

Both entry points use a separate QwenPaw.NET profile in local application data. Pass `--profile <directory>` or set `QWENPAW_DOTNET_HOME` to change it. Workspaces and conversation history stay there when you replace the app. A new build never needs your existing profile copied into its installation directory.

The archive excludes model weights, provider credentials and optional external programs. Codex requires an installed, signed-in Codex CLI and uses that account. The selected provider receives your requests and may charge for model use. Only approve tools and imported skills that you trust.

See the [source and detailed guide](https://github.com/miloszkukla/QwenPaw/tree/dotnet-11-avalonia/dotnet). Each archive includes the dependency notices in `ThirdParty.md` and the project license in `LICENSE`.
