# QwenPaw Visible Tab

An opt-in .NET 11 bridge for a single foreground Chrome tab. The [upstream Chrome plugin](../../../plugins/bundle/chrome) and [browser transport](../../../src/qwenpaw/browser/control_link/chrome) provide the Native Messaging framing, v2 handshake and command receipt design. This implementation ships its own [Manifest V3 popup](Extension/manifest.json) with a separate native host ID. The upstream debugger extension and its WebSocket helper are incompatible with this narrower protocol.

## Using the installed app

Run `qwenpaw chrome export ./qwenpaw-chrome` to generate both the companion and a manifest for the current CLI executable. Use a permanent installation and keep it at the same path. Complete the per-user registration below. Choose **Connections → Chrome** in the Avalonia app or start an interactive `qwenpaw chat --chrome-tab https://docs.example.org "Check the page dimensions"`. Send the message before switching to the tab, then enter the one-time pairing code in the popup. Do not paste it in chat.

The desktop and CLI end the share with that turn. Navigation to another document, changing the model, leaving the chat and closing the popup revoke access. A secret sent in text is part of the chat history. Only select passages you want the model to receive.

## Integrating the host

Run the native-host dispatch before starting a profile, logger, UI or general CLI. Chrome supplies its extension origin as the first argument. Other arguments can include a parent-window handle. Reserve stdout for Native Messaging frames.

```csharp
using QwenPaw.Chrome;

if (args.Length != 0 && args[0].StartsWith("chrome-extension://", StringComparison.Ordinal))
    return await ChromeNativeHost.RunAsync(args[0],
        Console.OpenStandardInput(), Console.OpenStandardOutput(), cancellationToken);
```

Use one long-lived bridge per desktop host. Constructing it leaves it disabled. Only an explicit owner action should call `Enable`. Keep the pairing code out of logs, chat, clipboard history and persistent settings.

```csharp
await using var bridge = new ChromeBridge();
ChromeInstallation files = ChromePackage.Export(newPrivateDirectory, absoluteNativeHostExecutable);
ChromePairing pairing = bridge.Enable(chat, new ChromeOptions("https://docs.example.org"));
ShowPrivateCodeToOwner(pairing.Code, pairing.ExpiresAt);

// In the runtime's extension callback for interactive local chats
var tools = bridge.BindTools(chat);

// On chat or agent switch, replacement, archival, deletion, logout or revocation
await bridge.DisableAsync();
```

- The host must disable the current share on a selection change. Bindings compare agent, chat, storage and session IDs. Only an unarchived, local console chat receives the tool. A later pairing invalidates old bindings.
- `bridge.Status` is safe for a status panel. It reports `Disabled`, `Pairing`, `Connected`, `Pending`, `Disconnected` or `Expired`, identifiers, selected origin, tab ID, pending action and deadline. It contains no code, page path, title or selected text.
- The initial request may wait for pairing. A user can submit a message on the desktop, then switch to Chrome with their one-time code. The default pairing window is 120 seconds, the action window is 45 seconds and the share lasts up to 600 seconds. Configurable ranges are 1–300, 1–90 and 1–1,800 seconds respectively.
- The `chrome_tab` binding is marked as delegation. The mandatory owner decision is in the foreground extension popup. A second desktop approval would move focus away and revoke the share. Keep this binding limited to trusted, interactive, local sessions. Never substitute a headless client for the popup.

## Installation prerequisites

Use a trusted, locally installed Chrome 106 or later with [document-specific scripting](https://developer.chrome.com/docs/extensions/reference/api/scripting), [activeTab](https://developer.chrome.com/docs/extensions/develop/concepts/activeTab) and [Native Messaging](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging) enabled. Both processes must run as the same user on the same machine. The bridge opens no TCP port.

- Linux and macOS use a Unix-domain socket with owner-only permissions. Both processes must use the same local temporary directory. The socket path must fit in 103 UTF-8 bytes.
- Windows uses a [local named pipe](https://learn.microsoft.com/en-us/windows/win32/ipc/named-pipes). The host creates the first instance with an explicit access list that allows only the current account and denies network logons. Each end verifies the owner and access rules on its open handle before exchanging messages. If verification fails, the share stops. Use the same version of the desktop and command line.

1. Export to a new private directory. Use an absolute executable path for a native apphost or a self-contained executable that performs the dispatch above. A DLL or the general `dotnet` launcher alone cannot serve as this manifest's executable.
2. Register `files.ManifestPath` for this user using the platform's [Chrome host registration instructions](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging#native-messaging-host-location). The exporter writes files only. It never changes a browser profile or registry key.
3. In Chrome's extensions page, enable developer mode and load `files.ExtensionDirectory` unpacked. Confirm the extension ID is `npejjopeglmnjlelheimgckbdajfphog` and the only requested permissions are `activeTab`, `scripting` and `nativeMessaging`. Protect the installed files and executable from modification.
4. Choose one HTTPS origin in QwenPaw. Use a public DNS name on the default port without a URL path, credentials or wildcards. Open a fully loaded page at that exact origin. Optionally select a short passage first.
5. Open **QwenPaw Visible Tab** from Chrome's toolbar. Verify the origin and tab number, paste the one-use code and click **Pair this tab**. Keep the popup open. Review every action and either decline or approve once. A fresh code is required after the share ends.

| Desktop Chrome platform | Per-user registration |
| --- | --- |
| Linux | Copy `com.qwenpaw.visible.json` into `~/.config/google-chrome/NativeMessagingHosts/`. |
| macOS | Copy it into `~/Library/Application Support/Google/Chrome/NativeMessagingHosts/`. |
| Windows | Set the default string under `HKCU\Software\Google\Chrome\NativeMessagingHosts\com.qwenpaw.visible` to the absolute manifest path. |

To uninstall, disable the share, remove the unpacked extension, remove its per-user registration and delete the exported files.

## Actions and limits

The tool accepts just one field, for example `{"action":"scroll_down"}`. The model cannot select a tab, URL, origin, element, script or input value.

| Action | Exact result and effect |
| --- | --- |
| `current_surface` | Report the tab ID, origin, viewport dimensions and reading progress. |
| `scroll_up`, `scroll_down` | Move up or down by 75% of the viewport, capped at 480 pixels, and report the resulting dimensions and progress. |
| `read_selection` | Share a previewed, owner-selected passage of at most 1,024 characters. It must remain unchanged, fully visible and within one text node of a paragraph, heading, list item or block quotation. |

The extension has no background service worker, all-sites grant, external message route, raw debugger path, cookie access or local file access. It never offers navigation, screenshots, typing, form control, downloads, uploads or arbitrary code. It rejects editable, hidden, form and code selections and screens for common credential patterns. A static text passage can still contain private information. Check the preview before consent. Selected text is returned to the model and can remain in the chat history. Treat all selected text as untrusted.

Closing the popup, losing focus, navigation, changing tabs, disconnection, cancellation or expiry ends the grant. Approval sends a request-specific decision to the desktop. The popup requires a matching live commit and rechecks the exact foreground document before acting. The protocol allows one outstanding request and never automatically replays commands. Cancellation cannot reverse an action that has already occurred. Check the visible page after an uncertain result.

## Wire protocol and testing

The helper accepts only the pinned extension origin. A fresh 32-byte code authenticates both peers over the local connection with a challenge bound to the exact tab, document and origin. Each share accepts a single authenticated connection. The pairing secret is never sent over this connection or written to disk by the bridge. The protocol uses little-endian length-prefixed UTF-8 JSON with a 16 KiB frame cap, `hello` / `hello_ack` version 2, `command.execute`, one owner decision, `command.commit` and a validated `COMPLETED` receipt. The extension keeps at most 256 action IDs during a share. A failed or partial receipt disconnects the session.

From the `dotnet` directory run both suites.

```sh
dotnet test tests/QwenPaw.Chrome.Tests -c Release
node --test tests/QwenPaw.Chrome.Tests/popup.test.mjs
```

The .NET tests use private streams, Unix-domain sockets and Windows named pipes. The popup tests use Node's test runner with synthetic Chrome and document objects. They require no browser, network service or credentials. Actual loading, platform registration and behavior in a real browser remain unverified.
