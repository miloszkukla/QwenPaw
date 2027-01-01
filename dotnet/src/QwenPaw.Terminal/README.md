# Project terminal

`QwenPaw.Terminal` is a native Avalonia 12 window for one interactive shell at a time. It targets .NET 11. The client has no reference to a model, agent runtime, web service, Hub or owner profile.

## Open from Coding

Add a project reference to `../QwenPaw.Terminal/QwenPaw.Terminal.csproj` and use the desktop's existing Fluent theme, token resources and component styles. After the local user chooses the project and confirms host access, call the following on the UI thread.

```csharp
using Avalonia.Controls;
using QwenPaw.Terminal;

public static class CodingTerminal
{
    public static Task OpenAsync(Window owner, string trustedProjectDirectory)
    {
        return new TerminalWindow(trustedProjectDirectory).ShowDialog(owner);
    }
}
```

The constructor requires an existing absolute directory. Resolve the current selection at the time of the click and handle `ArgumentException` or `DirectoryNotFoundException` if it is no longer available. Showing the window displays the directory and the scope of access. **Start shell** is the only way to launch a process. The parameterless constructor exists for the Avalonia resource loader and leaves launch disabled.

Keep the command local and user-operated. Do not bind it to a model, tool, HTTP route, remote control surface, startup handler or saved automation. There is no public launch, input, clipboard, command, transcript or session API. PTYs and test seams are internal.

## What the user can do

- Type text and use Enter, Tab, Backspace, arrows, Home, End, Insert, Delete, Page Up, Page Down, function keys and Ctrl-letter combinations. F6 moves focus between the terminal and toolbar. Escape goes to the focused shell, cancels paste review, or is consumed locally. Ctrl+C interrupts when there is no selection.
- Select with the pointer or Ctrl+Shift+Left/Right/Home/End. Ctrl+Shift+A selects the display. Copy or Ctrl+Shift+C copies the selection, or the retained output when nothing is selected. Ctrl+C copies a selection. Display refresh pauses while text is selected. The reader continues draining into bounded scrollback.
- Paste uses the button, Ctrl+V, Ctrl+Shift+V or Shift+Insert. Single-line text is sent directly. A carriage return or newline, including a trailing one, requires explicit review. The preview holds the original clipboard snapshot with normalized line breaks. Cancel has initial focus. Replacing the clipboard cannot replace the reviewed text. A shell exit or input-mode change invalidates approval. Bracketed paste follows the shell's mode.
- Clear resets the display. It does not erase the command line in the running shell. Stop shell terminates the current session. Closing the window requests cleanup, and a fresh session requires another deliberate start. The window retains final output and the available exit status until cleared, restarted or closed.

## Trust and platform requirements

A command has the desktop user's OS permissions and can access files, credentials on disk, network services and other resources outside the project. The directory is a starting location. The window does not enforce filesystem isolation or defend against a malicious project or user. Check the directory and trust the local account. The application writes no terminal transcript. Clipboard contents and files produced by programs can outlive the window.

| Platform | Implementation and requirements |
| --- | --- |
| Linux x64 and ARM64 | Linux 5.4+, glibc 2.36+, mounted `/proc`, usable PTY devices, pidfds and `/bin/bash`. Starts `/bin/bash --noprofile --norc -i` with a fresh session, a controlling slave, a reset signal mask and unrelated descriptors closed. The environment is built from fixed values for PATH, SHELL, TERM, LANG, HOME, INPUTRC, HISTFILE, HISTSIZE and PS1. HOME, INPUTRC and HISTFILE point to `/dev/null`. User startup scripts, saved history, home-relative settings and inherited application credentials are absent by default. |
| Windows 10 version 1809 or later | Uses native ConPTY and the absolute system `cmd.exe /D` with AutoRun disabled. Only ComSpec, Path, SystemRoot and windir are supplied. A local drive directory is required. The process starts suspended and is assigned to a kill-on-close job before resuming. Incompatible parent job policies can prevent startup. If the host reports `E_NOTIMPL` for a resize, the shell keeps its last accepted dimensions. The footer marks them as fixed. Other errors still end the session. |
| Other systems | Launch is disabled. There is no redirected-pipe fallback. macOS would need separately verified controlling-terminal setup, descriptor isolation and process cleanup. |

Linux cleanup targets jobs in the shell's session via pidfds and reaps the shell. Programs that create independent sessions can survive. Windows cleanup relies on the owned job. Shutdown is asynchronous, with a bounded wait at normal process exit. Abrupt application or OS termination can interrupt cleanup.

## Display and limits

The project uses the desktop's Avalonia and Lucide.Avalonia versions plus XenoAtom.Ansi 1.7.1 for character widths. It calls native OS PTY APIs directly. There is no external terminal emulator, helper installation or JavaScript runtime.

- The screen processes UTF-8 incrementally, handles common cursor, erase, scroll, edit and alternate-screen sequences, and shows selectable plain text. Terminal strings such as OSC and DCS are discarded. Output cannot set the window title, access the clipboard, launch a link or invoke an application action.
- This is a text terminal with limited VT support. ANSI colors, graphics, mouse reporting, device replies, full grapheme shaping and history reflow are unavailable. Some full-screen programs will display imperfectly. The Linux TERM value describes the key protocol and does not guarantee complete xterm emulation.
- The PTY follows the available area within 20–320 columns and 5–120 rows. A frame retains up to 262,144 UTF-16 code units, with at most 8,192 scrollback lines in addition to the live screen. Rendering is coalesced separately from input and output.
- Paste accepts up to 16,384 UTF-16 code units. Tabs, embedded terminal controls, malformed surrogates and certain invisible direction or line controls are rejected. The input queue holds up to 256 operations and 32,768 code units including an outstanding write. A full queue reports that some input was dropped. Check the prompt before pressing Enter.

## Offline verification

Run from the repository root with the .NET 11 SDK.

```sh
dotnet build dotnet/tests/QwenPaw.Terminal.Tests -c Release
dotnet dotnet/tests/QwenPaw.Terminal.Tests/bin/Release/net11.0/QwenPaw.Terminal.Tests.dll
```

Tests use synthetic terminal streams, headless Avalonia with an isolated clipboard, disposable folders and known local commands. Set `QWENPAW_TEST_TERMINAL_FRAMES=1` to capture test frames in the build output directory. Linux x64 exercises the real PTY, controlling terminal, resize, Unicode, Ctrl+C, exit codes, descriptor and environment isolation, blocked writes and job cleanup. The Windows tests cover isolated `cmd.exe` input and output, exit codes, resizing, cancellation and repeated disposal. Only the dedicated resize check skips on a host that explicitly lacks resize support. Windows ABI and environment tests also run on Linux.

The Windows x64 test executable ran in a Wine 10 console window. The shell checks passed with a fixed size. Wine's redirected standard streams did not behave like an attached console. This leaves native Windows and ARM64 terminal behavior, IMEs and screen readers unverified.
