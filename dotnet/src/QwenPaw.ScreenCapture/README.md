# Owner-requested desktop capture

`QwenPaw.ScreenCapture` provides the native, local portion of the upstream [desktop screenshot capability](../../../src/qwenpaw/agents/tools/desktop_screenshot.py). It has no runtime package dependencies. It never registers a model tool, monitors the desktop, writes a file, uses the clipboard or delivers an attachment.

## Host contract

Create a `ScreenCaptureService` for the local owner. Construction checks OS and session type without opening a display. `IsSupported` identifies an available backend. `UnavailableReason` explains when the platform or session is unsupported. Permissions, native libraries and display availability are verified when a capture is requested.

1. Explain the scope of the capture before the user requests it. It may include other applications, unrelated conversations, credentials or notifications. The app itself may appear.
2. Call `CaptureAsync(userInitiated: true, cancellationToken: token)` only from a new, explicit owner action. The flag is a guard against accidental invocation. The host is responsible for authenticating the owner and the gesture. Keep this API out of tool, plugin, agent, remote, scheduler and automatic retry paths.
3. Decode `CapturedScreen.OpenPng()` into the native preview. Display the exact image to the user. Never attach, send or save it automatically.
4. Only after a separate attachment confirmation, use `CopyPng()` to stage the reviewed bytes as an `image/png` attachment for the intended chat. An attachment has its own lifecycle. A further normal send action remains necessary.
5. On rejection, dismissal, cancellation or chat switch, release the host bitmap and dispose the preview. If a chat changes while capture is pending, cancel its token and discard any returned preview. A copied attachment is owned by the caller.

```csharp
// Inside the trusted desktop's confirmed capture handler
using var preview = await service.CaptureAsync(userInitiated: true, cancellationToken: token);
using var source = preview.OpenPng();
// Let the host show source, check the chat identity again and ask for confirmation.
if (await ConfirmAttachmentAsync(source, token))
{
    byte[] attachment = preview.CopyPng();
    StageForReview(attachment, "image/png");
}
```

`Width`, `Height` and `ByteCount` describe the final PNG. `OriginalWidth` and `OriginalHeight` are the source dimensions. Each call to `OpenPng()` returns a new read-only stream borrowing the same buffer. Keep the preview alive until decoding finishes. Dispose clears the service-owned PNG. The service clears its working pixel and encoding arrays after use. This does not erase caller-owned copies, OS display buffers or host bitmap caches.

## Platforms

| Scope | Capture source | Limits |
| --- | --- | --- |
| `VirtualDesktop` | Windows GDI, current virtual desktop bounds including negative monitor origins | Application DPI awareness and OS capture restrictions apply. Protected content can appear blank |
| `MainDisplay` | macOS Core Graphics main display | Requires previously granted Screen Recording access. Preflight never requests permission. If the OS blocks or removes the legacy image API, use manual attachment |
| `X11Screen` | Linux libxcb, one local X11 root screen selected by the session's display number | Includes monitors sharing that root. Requires a 24- or 32-bit TrueColor visual with little-endian 32-bit pixels. Remote display names are rejected |
| `Unavailable` | No capture backend | Includes native Wayland and XWayland sessions. No fallback to a different display, shell command or clipboard |

Only full-screen capture of the documented scope is implemented. There is no interactive window selection or mandatory cursor overlay. The Windows and macOS adapters compile on the Linux development host. They require separate verification on their respective platforms.

## Bounds and failures

Source dimensions must be positive, no larger than 16,384 pixels per axis and no more than 33,554,432 pixels total. The encoder converts one top-down BGRA snapshot to an opaque RGB PNG. The preview preserves the full extent, never upscales and fits within 1,920 × 1,200 pixels and 2 MiB. If needed, additional reductions use the same in-memory frame. The PNG includes only IHDR, IDAT and IEND chunks. Removing metadata does not redact sensitive visual content.

Only one acquisition runs at once within the process. A concurrent request fails immediately. After cancellation or a ten-second deadline, any late result is discarded. An uninterruptible native call may still be unwinding and retains the capture slot until it returns. There is no queued or automatic second capture.

Handle `UnauthorizedAccessException`, `PlatformNotSupportedException`, `InvalidOperationException`, `TimeoutException` and `OperationCanceledException`. A failure never produces a partial preview. Use a generic status message and let the user choose whether to try again.

## Offline verification

Run `dotnet test dotnet/tests/QwenPaw.ScreenCapture.Tests -c Release --no-restore` after restoring the test dependencies. Tests inject synthetic buffers and clock-independent blocking fixtures. Test-only SkiaSharp decodes the resulting PNGs independently. The Linux native test requires `/usr/bin/Xvfb` and libxcb. It starts an isolated, empty two-screen server with TCP disabled, clears the child environment, provides empty authentication and checks the Unix peer PID against the process it started **before requesting pixels**. It never uses the ambient display or clipboard. The test skips on hosts without this fixture.
