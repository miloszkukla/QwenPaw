# Native Snowpaw companion

`QwenPaw.Pet` exposes the bundled [QwenPaw Pet](../../../plugins/bundle/qwenpaw-pet/README.md) sprite package and a clock-driven state machine for .NET 11. The host chooses whether and where to display the pet. The library starts no window, listener, timer or process. It performs no startup registration, downloads, installation or disk writes.

## Host contract

Use one `PetController` per profile. Use stable, profile-local chat keys, including the agent key if chat IDs can collide. Keep the controller and package independent so a host can switch sheets while preserving live runs. Wait for successful validation and bitmap creation before replacing a working sheet.

```csharp
using QwenPaw.Pet;

var pet = PetPackage.LoadSnowpaw();
using var source = pet.OpenSpriteSheet();
// The Avalonia host can now construct a Bitmap from source.

using var controller = new PetController
{
    ReducedMotion = true,
    NotificationsEnabled = true
};
var run = controller.BeginRun("chat-1");
controller.Apply("chat-1", run, PetEvent.Running);
controller.Apply("chat-1", run, PetEvent.ApprovalPending, "approval-1");
PetSnapshot display = controller.Snapshot("chat-1");
// Render display.Bubble as plain text and crop the sheet using display.Frame.
// Observe a decision made separately by the host.
controller.Apply("chat-1", run, PetEvent.ApprovalApproved, "approval-1");
controller.Apply("chat-1", run, PetEvent.Done);
```

- `PetPackage.LoadSnowpaw()` lazily reads and validates the original embedded Snowpaw manifest and WebP once. The bytes are unchanged. `await PetPackage.LoadAsync(selectedPath, token)` reads a local folder or ZIP chosen by the user. Each `OpenSpriteSheet()` returns an independent read-only stream over the validated bytes. Dispose streams and host bitmaps after use. Never reopen the manifest's filename to render a loaded package.
- Paint only in the host UI. Crop the original sheet to `Frame.X`, `Y`, `Width` and `Height`, all in source pixels. Scale the destination rect as needed. `NextUpdateMilliseconds` is the minimum time to the next frame or lifecycle deadline. Zero means no scheduled update is needed. Refresh immediately after events, chat changes or preference changes. Stop polling while hidden. Elapsed time is monotonic, so snapshots catch up on resume.
- `ReducedMotion` displays frame zero of each pose and preserves event deadlines. `NotificationsEnabled = false` suppresses bubble text. The display model has only a typed event, pose, crop, generic caption, active flag, approval count and update delay. No identifiers, user message, tool name, arguments, result or exception text enter that model. A host may localize the fixed captions from `PetSnapshot.Event` when notifications are enabled.
- `BeginRun` creates an opaque generation number. Keep it with the original operation and pass it to every `Apply` call. Starting another run for that chat invalidates the older number. Positive sequence numbers must increase within the run. The default zero uses arrival order. Rejected, blocked, duplicate and stale events return false.
- Supply matching opaque approval IDs for pending and resolution events. A host with a single outstanding request can omit the ID at both ends. Resolving one request preserves every other pending request. `ApprovalBulkCancel` clears the current run's pending set. Approval events are observations only. The controller cannot authorize, deny or cancel work.
- Send one terminal event for every run. `Done`, `Cancelled` and `Error` close the generation, clear pending requests and suppress later updates. Call `Forget(chatId)` on removal, `Clear()` on profile switch and `Dispose()` when disabling the companion. Dispose host timers and detach event subscriptions separately. The controller stores no history on disk.

## Timing and limits

Pose order and frame durations follow the plugin's [executable sprite table](../../../plugins/bundle/qwenpaw-pet/qwenpaw_pet_desktop/sprites.py). The 1,536 × 1,872 atlas contains 8 columns and 9 rows of 192 × 208 cells. `PetAnimation.GetSpec` reports the row, number of frames, regular duration and final hold. `FrameAt(state, elapsed, reducedMotion)` can also drive an isolated preview. The controller has no automatic startup greeting or shutdown action.

| Event | Pose | Transition |
| --- | --- | --- |
| New generation | Jumping | Thinking after 1,500 ms unless superseded |
| Running or tool detected | Running | Next accepted event |
| First token | Running right | First occurrence only |
| Tool result or approval pending | Review | Pending approvals take precedence over tool and stream updates |
| Approved | Running | Thinking after 1,500 ms |
| Denied, resolved or bulk cancelled | Idle | Thinking after 1,200, 900 or 900 ms respectively |
| Approval timed out | Failed | Thinking after 1,500 ms |
| Done | Waving | Idle after 3,500 ms |
| Cancelled | Waiting | Idle after 1,200 ms |
| Error | Failed | Idle after 2,500 ms |

Up to 128 chats are retained per controller. A new chat can evict a finished generation. It cannot evict an active generation. At capacity, `BeginRun` throws `InvalidOperationException` if every tracked chat is active. The host can skip the optional visualization in that case. Chat and approval keys are limited to 256 characters. Pending and resolved approval IDs together are capped at 128 per run. Unknown chats read as idle without allocating state.

## Local package validation

A package includes `pet.json` and a relative `spritesheetPath`. The ID defaults to the folder or archive name. Names use ASCII letters and digits, dots, underscores or hyphens and begin with a letter or digit. The reader rejects device names, traversal, backslashes, network URLs, UNC paths and symbolic links. Localized display names and descriptions are plain untrusted text. Render them only as text in a package picker.

The manifest limit is 16 KiB, the image limit 8 MiB and the ZIP limit 10 MiB. ZIPs can contain the pair at the root or under one wrapper directory. Directories leading to the sheet are allowed. The reader checks local headers, the central directory, CRCs, size and expansion limits, duplicates, unsafe paths and special entries before returning a snapshot. It accepts regular stored and deflated entries and rejects encrypted, split, ZIP64, commented and unrelated file payloads. Extra files in a selected folder are ignored. No archive member is extracted.

The reader accepts static WebP and 8-bit non-interlaced PNG with a restricted chunk set. It rejects animation, compressed metadata, wrong dimensions and incomplete decoding. The library uses the desktop's SkiaSharp 3.119.4. The Linux native package is a test-only reference. A standalone host must provide matching native Skia libraries. Up to two local loads run concurrently. Cancellation is checked during reads and around the bounded native decode. An in-progress codec call completes before cancellation returns.

Linux pins each path component and rejects nonregular or multiply linked files. On other desktop platforms the reader checks paths for reparse points and links before and after opening. Select trusted local storage. Mounted network volumes and concurrent hostile directory replacements on those platforms are outside the portable checks. A failed selection can throw `InvalidDataException`, `IOException`, `UnauthorizedAccessException`, `ArgumentException` or `OperationCanceledException`. Keep the prior selection and display a generic error without leaking filesystem details.

## Offline verification

Run `dotnet test dotnet/tests/QwenPaw.Pet.Tests -c Release --no-restore` from the repository root after restoring dependencies. Tests use the existing Snowpaw bytes, temporary folders and ZIPs, synthetic IDs and a deterministic clock. They verify the original sheet hash, all 57 active frames, row timing, lifecycle races, approval isolation and package rejection paths. No new artwork or external service is needed.
