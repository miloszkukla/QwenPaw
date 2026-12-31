# Standalone browser

This .NET 11 library implements the standalone browser tool using a locally installed Chromium, Chrome or Edge. It requires no Node installation, driver download, browser extension or remote debugging listener. Keep the operating system browser sandbox available and run as a regular user.

## Hosting

Use one long-lived service per host. The host chooses the executable, display mode and network policy. A model cannot grant access, alter these settings or select a profile.

```csharp
await using var browser = new BrowserService();
browser.Enable(agent.Id, new BrowserOptions(
    ExecutablePath: BrowserService.LocateExecutable(),
    AllowedOrigins: ["https://docs.example.org"],
    Headless: true,
    TimeoutSeconds: 30));

IReadOnlyList<ToolBinding> bindings = await browser.BindToolsAsync(chat, cancellationToken);
// Combine bindings with the other tools registered with PawRuntime.
await browser.CloseAsync(agent.Id, chat.Id);
await browser.DisableAsync(agent.Id);
```

Binding and enabling are lazy. Each chat starts a fresh process and temporary profile on the first approved navigation. Tabs within that chat share site storage. Other chats and agents use separate profiles. Call `CloseAsync` when deleting a chat. Call `DisableAsync` when revoking permission or changing the policy. Revocation cancels queued and active actions and invalidates earlier bindings. Disposing the service closes all sessions. Cancellation during a command or expiration of its deadline closes that session so unfinished navigation cannot silently continue.

The `browser` definition always requires approval. Register it with `PawRuntime` so noninteractive runs are denied and every interactive action, including snapshots and screenshots, requires a new approval for that precise call. A raw binding delegate is a privileged post-approval interface for trusted hosts.

## Actions

- Open a URL with `{"action":"open","url":"https://docs.example.org/"}`. Use `new_tab`, `pages`, `switch_page`, `close_page`, `goto`, `go_back`, `go_forward`, `reload` and `close` to manage navigation. A chat supports up to 12 tabs.
- Inspect `current_surface`, `snapshot` or `screenshot`. Snapshots use Chromium's accessibility tree, support a case-insensitive `query` filter, and return bounded text with short-lived refs. Screenshots are PNG attachments. All page content is untrusted.
- Choose one element via `ref`, `role` and optional `name`, `label`, `placeholder`, `text` or a CSS `selector`. Example `{"action":"fill","label":"Search","value":"trees"}`. A new snapshot replaces refs for that tab. Navigation invalidates old refs.
- Use `click`, `dblclick`, `hover`, `scroll`, `focus`, `blur`, `fill`, `type`, `clear`, `press`, `check`, `uncheck` and `select_option`. Text editing sets the control value and emits input and change events. Named keys and mouse actions use Chromium input events. Use `wait_for`, `count`, `inner_text`, `input_value`, `is_visible`, `is_enabled` and `bounding_box` for assertions. Use `timeout_ms` to shorten an action deadline.
- Use `handoff` for a human step. A paused session allows only `close` until the host calls `Resume(agent.Id, chat.Id)`. For visible human interaction choose `Headless: false` before launch. The headless mode can pause but has no interactive window.

## Scope and limitations

Only HTTP and HTTPS navigation is available. Set explicit `AllowedOrigins` to restrict the browser to exact origins. This mode combines request interception with Chromium proxy bypass rules. All other origins route to a deliberately unresolvable proxy. Local and private literal addresses require explicit grants. When the option is omitted, the default accepts ordinary public-looking URLs and filters common local hostnames and private address literals. DNS resolution, browser internals and lower-level network protocols need an operating system or network policy for strict egress isolation.

Interactions run in the main frame. Pop-ups, downloads, uploads, arbitrary scripts, raw debugging commands, profile access and credential automation are outside the tool surface. Common password, file and verification controls are rejected. Web pages can display sensitive data anywhere. Review the destination, exact action and potential screen contents before approving. The temporary profile is removed on normal shutdown with bounded retries. A host crash can leave temporary files.

The private transport uses [Chromium's pipe protocol](https://chromium.googlesource.com/chromium/src/+/main/content/browser/devtools/devtools_pipe_handler.cc) with fixed descriptor mapping on POSIX and [inherited anonymous pipe handles on Windows](https://chromium.googlesource.com/external/github.com/chromedp/chromedp.git/%2B/refs/heads/main/docs/decisions/2026-10-04-the-pipe-works-on-windows.md). The real browser tests have been exercised on Linux Chrome 154. The macOS and Windows launch paths still need native-machine verification.

## Tests

From the repository root, run `dotnet test dotnet/tests/QwenPaw.Browser.Tests -c Release`. Protocol and policy checks run without a browser. Real browser checks use a synthetic loopback HTTP server, and skip only when no supported local executable is found.
