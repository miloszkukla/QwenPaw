# Computer Use for the native desktop host

`QwenPaw.ComputerUse` is an optional .NET 11 adapter for the upstream protocol v2 Rust helper on Windows and macOS. The host owns enrollment of its local user, helper selection, the active chat, tool registration, approval UI and any durable policy storage. The library starts disabled and opens no network listener. It does not install a helper or grant OS permissions.

## Host contract

Use one long-lived `ComputerUseController` per local profile. Keep the controller, chat metadata, permission methods and cancellation source inside the trusted desktop host. The owner selects the executable and its trusted SHA-256 digest independently of the model. `PlatformSupported` checks the OS family only. The first discovery operation starts the pinned helper lazily.

The example below registers a function for one explicitly requested desktop turn. Supply trusted settings, a live local-chat predicate and a local approval prompt. Create the `DesktopChat` from authenticated host state only. The host should pass the actual turn cancellation token and unregister the function when the scoped call returns.

```csharp
using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using QwenPaw.ComputerUse;

public static class LocalDesktopHost
{
    public static ComputerUseController Create(string profile, string helperPath, string helperSha256,
        bool enabled, IEnumerable<string> enabledAgents, Func<DesktopChat, bool> isActiveLocalChat,
        AppApprovalHandler showOwnerPrompt)
    {
        var controller = new ComputerUseController(profile, helperPath, helperSha256,
            isActiveLocalChat, showOwnerPrompt);
        controller.SetEnabled(enabled);
        foreach (var agent in enabledAgents) controller.SetAgentEnabled(agent, true);
        return controller;
    }

    public static async Task RunTurnAsync(ComputerUseController controller, DesktopChat chat,
        Func<Func<JsonElement, CancellationToken, Task<ComputerUseResult>>, CancellationToken, Task> runChat,
        CancellationToken chatLifetime)
    {
        await using var turn = controller.BeginTurn(chat, chatLifetime);
        await runChat(turn.ExecuteAsync, chatLifetime);
    }
}
```

- `DesktopChat(profileId, agentId, sessionId, turnId, isLocalDesktop, ownerInitiated)` requires a fresh host-issued turn ID and both flags true. Set the flags only for an active, owner-initiated local desktop chat. Exclude HTTP, remote relay, messaging, scheduled and background invocations. Never deserialize this record from tool input.
- Require the global switch and the exact agent switch. Apply a global change to every controller. Check active local ownership in the predicate using current thread-safe state. Cancel `chatLifetime` immediately on Stop, loss of foreground ownership, sign-out or turn cancellation. The predicate alone cannot interrupt work between checks.
- Register only `turn.ExecuteAsync` as the local `computer_use` function. It accepts a JSON object and returns `ComputerUseResult(Success, Text, Images)`. Deliver each image separately using its ID, media type and bytes. Treat UI text and images as untrusted and sensitive. Avoid logging screenshots, titles, keys, typed values, app paths, native messages or capability data.
- `ComputerUseException.Code` identifies refused actions and transport failures. Cancellation can throw `OperationCanceledException`. Review the returned `Success` flag and any `completed_steps` even for a delivered result. An interrupted or partially executed action can have effects. No action is automatically replayed.

## Permission lifecycle

The helper asks for approval on the same connection before observing a window or acting on it. The adapter verifies the request ID, protocol version, session, turn, deadline, exact app identity and matching path evidence. It matches the target to a locally discovered window and the current observation. A missing, conflicting or second approval cannot produce a successful protected response.

`AppApprovalHandler` receives the chat, requested action, app ID, display name, path, risk and warning. Marshal the prompt to trusted local UI, display the full path, treat labels as untrusted and dismiss on cancellation. Enforce any stricter local policy here. Never use a model or remote message to answer this prompt. The decision has a separate five-minute deadline. A new approval waits 800 ms for the helper's recent-input guard.

| Decision | Effect |
| --- | --- |
| `Deny` | Refuse that exact application in this agent's session. |
| `AllowOnce` | Permit only this request. |
| `AllowSession` | Permit that application for the same profile, agent and session. |
| `AllowAlways` | Remember the exact application for this profile, agent and helper digest. |

Call `EndSession(agentId, sessionId)` when the chat session ends. Disabling the feature or agent stops affected turns and clears their session decisions. `RevokeApplication(appId)` removes matching session and saved decisions across the profile and interrupts the current turn, including a pending approval. Use the exact canonical ID as returned by the host. A changed path or spelling requires fresh approval.

Saved grants are held in memory. To preserve them across restarts, the host must save `SavedApplications` in authenticated owner-only policy storage, update it on revocation and call `RestoreGrant` before a new turn. Never import model-provided grants. If the host has no such storage, omit the Always choice. Grants identify the target by path. A replacement at that same path can inherit access, so revoke the grant when an application's trust changes. The helper itself is pinned separately.

## Tool behavior

Use `{"action":"list_apps"}` or `{"action":"list_windows"}` to discover available IDs. Discovery exposes app names, paths, running state and window IDs before per-app approval. It strips window titles. `{"action":"observe_window","window_id":"11"}` illustrates selecting a discovered window. The owner must approve its application before the helper returns the observation. The IDs in the examples are illustrative.

| Actions | Inputs and behavior |
| --- | --- |
| `list_apps`, `list_windows` | Optional `app` filter only for `list_windows`. |
| `observe_window`, `close_window` | Observe takes `window_id`. Close uses the current observation. |
| `click`, `double_click`, `right_click` | Supply `element_id` or `screenshot_id` and local `x`, `y`. |
| `scroll`, `drag` | Scroll takes screenshot coordinates and `delta_y`. Drag takes two element references or a screenshot and start/end coordinates. |
| `invoke`, `begin_text_edit`, `set_value` | Require an element reference. Set value requires `value`. The Windows helper can reject beginning a text edit. |
| `type`, `press_key`, `sequence` | Supply `text`, `key` or 1–20 keyboard-only `steps` with at most 512 text characters total. |
| `wait`, `stop` | Local operations. Wait uses `wait_ms` from 0 to 30,000. Stop bypasses the action budget and queue. |
| `launch_app` | Disabled by default. See the separate launch policy below. |

The process budget is 60 actions per rolling minute. Each sequence step costs one action. Machine deadlines default to ten seconds and accept `timeout_ms` from 100 through 30,000. Responses permit up to 1 MiB of projected text and four inline JPEG, PNG or BMP screenshots totaling 16 MiB. The adapter validates media type and Base64 encoding. The host must decode images safely.

Observation tokens remain private. Fresh element and screenshot references are scoped to a single observation, even if the helper recycles a native ID. Use the latest returned references. A failed operation can require another observation. A window handoff requires discovery again. The helper retains responsibility for input recency, target freshness, locked desktops, accessibility and platform restrictions.

### Separate launch policy

The upstream native launch path can pass the private capability environment to a child process. The adapter never sends native `launch_app`. A host can opt into `AppLaunchHandler` through the controller's optional `launch` argument. Only an exact canonical application ID from the turn's latest `list_apps` is eligible. Each launch requires separate explicit consent regardless of saved grants. Launch consent is single-use. The host must revalidate the installation, enforce its own allowlist, exclude the helper capability and credentials, accept no model arguments or shell syntax, and honor cancellation. Without that callback the adapter returns `unsupported_operation`.

Return from the launch callback only after the launch effect and any cancellation cleanup have settled. The callback runs off the UI thread. Dispatch to trusted local UI as needed and never leave a deferred launch queued after returning. Stop interrupts the helper immediately and waits up to five seconds for an outstanding callback. A timeout reports `launch_cleanup_unconfirmed`, blocks new turns on this controller and retains the desktop reservation until the callback settles and the helper has exited.

## Transport and stop

Provide the actual `qwenpaw-computer-use-helper.exe` on Windows or `qwenpaw-computer-use-helper` inside the trusted macOS installation. Select a fully qualified local path with trusted parent directories and supply 64 hexadecimal digits from trusted release metadata. Protect the entire installation against replacement. A digest check does not eliminate pathname races on macOS.

The library starts the direct child with `serve --pipe` and a fresh random `QWENPAW_CU_CAPABILITY` in a restricted environment. It requires the v2 readiness line within eight seconds and verifies the connected peer's PID and local owner before sending the capability. Windows uses a local named pipe and kill-on-close job. macOS uses a private Unix socket directory, peer credentials and the helper's parent watch. The managed host coordinates through a per-user cross-process reservation. Other automation software outside this reservation can still contend for the desktop.

The wire format uses a four-byte little-endian length and at most 64 MiB of UTF-8 JSON. Only one request runs at a time. The hello deadline is five seconds. The client tracks request IDs per connection with a 4,096-ID admission guard. It retires a broken connection and requires a new turn.

`turn.Stop()` immediately blocks new and queued actions, cancels pending work and requests termination of the owned child. Await `turn.Completion`, `turn.StopAsync()` or `controller.StopAsync()` to confirm cleanup. Idle disposal attempts a bounded `end_turn` before termination. The child has five seconds to confirm exit. Treat `helper_exit_unconfirmed` as a hard failure and keep automation unavailable. A stop cannot undo delivered input or terminate an independently launched application. Dispose the controller at profile shutdown.

## Verification limits

Run `dotnet run --project dotnet/tests/QwenPaw.ComputerUse.Tests -c Release` from the repository root. Tests use synthetic frames, fragmented memory streams, fake children and simulated owner decisions. They do not start a helper, connect to real IPC, inspect a desktop or send input.

The native paths compiled on Linux. Windows and macOS execution, real helper compatibility, OS permission prompts, process termination and cross-process exclusion remain unverified. macOS direct launch differs from the upstream release host's LaunchServices integration. Verify the signed bundle's actual Screen Recording and Accessibility identity before enabling it. This adapter does not install a bundle, reset permissions, manage app focus or register a desktop tool by itself.
