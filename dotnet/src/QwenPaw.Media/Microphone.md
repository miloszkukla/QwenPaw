# Voice drafts

`MicrophoneRecorder` records the system's default input into memory. It never saves a file, transcribes audio, sends a request or starts in the background on its own. Opening the audio device can cause the operating system to ask for permission.

## Desktop integration

Start a single recording from a fresh local **Record** action. Show the recording state and the **Stop** and **Discard** controls immediately. Keep the capture tied to the initiating chat and draft. Cancel it if the chat changes, the window closes or the owner discards the draft.

```csharp
await using IMicrophoneRecording recording = await MicrophoneRecorder.StartAsync(
    cancellationToken: draftLifetime, maxDuration: TimeSpan.FromSeconds(60));

// The UI calls recording.StopAsync() to finish or recording.Cancel() to discard.
byte[] wav = await recording.Completion;
try
{
    // The host checks the same draft is active and confirms the destination.
    if (await ConfirmTranscriptionAsync())
        draft.Text = await transcriber.TranscribeWavAsync(wav, draftLifetime);
}
finally
{
    Array.Clear(wav);
}
```

Observe `Completion` even if the owner never presses **Stop**. It finishes automatically at the first limit. `StopAsync()` returns that same task and result, so the host should handle the result once. `Duration` measures collected samples, excluding device startup. Consume only complete samples delivered to the recorder. A final driver buffer still in flight at stop may be omitted.

Wait for `Completion` or `DisposeAsync()` before starting another recording. The recorder closes the device before publishing audio. `Cancel()`, the supplied cancellation token and disposal discard an active recording. A cancelled operation raises `OperationCanceledException`. An unavailable device, denied access, invalid audio block, empty recording or stalled input raises a display-safe `MediaException` from startup or completion. Disposal waits for cleanup and does not repeat those errors.

The host owns the completed byte array. Keep it unchanged through transcription and clear it after use or rejection. Require a separate confirmation before submitting to the selected transcriber. A remote transcriber uploads the WAV, while the local Whisper backend can use temporary files as described in [Voice attachments](README.md#voice-attachments). Show the resulting text as an editable draft and leave sending to the user.

## Bounds

- The output is a 44-byte WAV header followed by signed 16-bit little-endian PCM at 16,000 samples per second, mono.
- The default duration is 60 seconds. The hard limit is 120 seconds or 3,840,044 bytes, including the header. Smaller byte limits must fit at least one sample. An odd byte limit rounds down to the last complete sample.
- The recorder checks elapsed time and sample count separately. Five seconds without a delivered block fails the recording. Silent frames still count. A synchronous system call or an operating-system consent dialog must return before shutdown can finish.
- Capture uses short blocks and a bounded in-memory buffer. The recorder clears its working arrays after success, cancellation or failure. No software is downloaded or installed.

## System support

| Platform | Required local facilities |
| --- | --- |
| Windows | The system WinMM library and a microphone enabled for desktop applications. The reader polls [waveform input buffers](https://learn.microsoft.com/windows/win32/api/mmeapi/ns-mmeapi-wavehdr) and [resets the input](https://learn.microsoft.com/windows/win32/api/mmeapi/nf-mmeapi-waveinreset) before releasing them. |
| Linux | The system [ALSA library](https://github.com/alsa-project/alsa-lib) `libasound.so.2` and a working `default` capture device. PipeWire or PulseAudio setups need a functioning ALSA route. The reader uses nonblocking capture with software resampling enabled. |
| macOS | [Audio Queue Services](https://developer.apple.com/library/archive/documentation/MusicAudio/Conceptual/AudioQueueProgrammingGuide/AQRecord/RecordingAudio.html) and an app bundle with a nonempty [NSMicrophoneUsageDescription](https://developer.apple.com/documentation/bundleresources/information-property-list/nsmicrophoneusagedescription) in `Info.plist`. The recorder refuses to open the input without this key. Configure the [Audio Input entitlement](https://developer.apple.com/documentation/bundleresources/entitlements/com.apple.security.device.audio-input) as required by the app's signing and sandbox policy. |

The device or its system audio stack must provide the requested format. Choose the desired default input in system settings. This API has no device picker or automatic retry.

## Offline verification

From `dotnet`, run `dotnet test tests/QwenPaw.Media.Tests -c Release -m:1 --filter FullyQualifiedName~Microphone`. The tests use synthetic samples, fake devices, a simulated clock, local memory and an in-process transcription handler. They never call a system audio entry point. They check the native format layouts and error mapping. Hardware capture, operating-system consent and app signing require separate platform checks.
