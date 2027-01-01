# Team Hub window

`QwenPaw.HubClient` is an Avalonia 12 library targeting .NET 11. It opens a separate window for a member of an existing [trusted local Hub](../../Hub.md). The operator initializes and runs the Hub independently. The client never starts a service or reads the desktop owner's profile.

## Open from Connections

Reference `../QwenPaw.HubClient/QwenPaw.HubClient.csproj` from the desktop project. Call this on the Avalonia UI thread with the current owner window.

```csharp
using Avalonia.Controls;
using QwenPaw.HubClient;

public static class ConnectionsBridge
{
    public static void OpenTeamHub(Window owner, int port = 8000)
    {
        new HubWindow(port).Show(owner);
    }
}
```

`new HubWindow()` uses port 8000. `new HubWindow(int port)` accepts 1 through 65535. For a Hub launched with port 0, pass its actual assigned port. The sign-in screen also allows editing the port. Use `await new HubWindow(port).ShowDialog(owner)` for a modal surface.

The window expects the desktop's Fluent theme, Inter font, token resources and component styles. Its controls use the existing light and dark brushes, Lucide icons, accessible names, keyboard focus order and live status text. Each window owns its session and drafts. No owner database, settings, credentials, API client or runtime is passed in.

## Member and administrator actions

- **Sign in or join.** Use the exact local Hub port. Joining consumes a single-use invitation and returns to sign-in. Registration never signs the member in automatically.
- **Account.** Refresh to see the current period, measured and conservatively charged tokens, reservations, remaining allowance and runtime state. Members can start, stop and restart their own runtime. Administrators can select individual accounts to view usage and start, stop, restart, enable or disable their runtimes. Stop, restart and disable require confirmation. Budget editing and password administration are outside this window.
- **Invitations.** Administrators can issue 1–100 codes valid for 1–2,160 hours, page through batch history and confirm revocation of unused codes. Copy new codes privately before hiding, refreshing or leaving the page. History omits the codes. Anything manually copied can remain in the system clipboard.
- **Chat.** Opening Chat can start the signed-in member's runtime. Selecting someone else on Account never switches chat identity. Choose an enabled agent, select an unarchived chat or start a new one. Enter sends and Shift+Enter inserts a newline. Older messages loads a previous page of up to 50 records. Latest returns to the current page. Refresh reloads agents and history. The client renders user and assistant text. It omits attachments, tool payloads and approval decisions.

## Boundaries and recovery

The only destination is plain HTTP on literal `127.0.0.1` with an explicit port. Redirects, proxies, cookies and ambient credentials are disabled. Verify the port with the operator before entering credentials. A local process that controls the chosen listener could read them. Follow the [Hub trust and model guidance](../../Hub.md) for shared process privileges, server-side history and any local inference service that receives messages.

The window requests Hub scope `all` for account and chat access. Role and profile authorization remain on the server. It keeps the bearer in memory and clears the view on sign-out, close, expiry or an authenticated 401. Expiry is checked on requests and every 15 seconds. Revocation can take until the next request to become visible. The client does not persist secrets or transcripts. Clearing a control does not guarantee erasure of managed memory.

Stop uses the exact run ID returned by the API. A stop pressed before the response headers waits for that ID. A lost connection or closed window before headers can leave a turn running. The client never guesses the ID or automatically resends. Refresh history and inspect the conversation before retrying. Existing active turns support stop and refresh. Automatic reconnection and approval submission are unavailable.

On sign-out or close, the window clears the local view immediately. It allows up to two seconds to request cancellation of a known turn it started, within a four-second overall logout deadline. A network failure or process exit can prevent server-side cancellation or revocation. A failed logout reports the unconfirmed revocation when the window stays open.

The composer accepts 64,000 characters and keeps up to 32 draft entries in memory. The live view keeps the latest 100 message controls. Use Refresh and Older messages for saved history. Chat lists are limited to 10,000 items and JSON responses to 8 MiB. Streams are bounded to 30 minutes, 32 MiB total, 2 MiB per event and 16,384 events. Oversized or malformed replies stop observation.

## Offline verification

Run from the repository root with the .NET 11 SDK.

```sh
dotnet build dotnet/tests/QwenPaw.HubClient.Tests -c Release
dotnet dotnet/tests/QwenPaw.HubClient.Tests/bin/Release/net11.0/QwenPaw.HubClient.Tests.dll
```

The tests use disposable profiles, the real Hub control routes and native API pipelines in memory, a fixture router, a deterministic agent loop and simulated streamed replies. They open no listening sockets and need no user account or model. Headless Avalonia tests render both themes with the desktop resources at 700, 1,000 and 1,280 device-independent pixels wide. Set `QWENPAW_TEST_HUB_FRAMES=1` to save synthetic frames in the test output directory. Live HTTP forwarding, platform screen readers and native window manager behavior require separate verification.
