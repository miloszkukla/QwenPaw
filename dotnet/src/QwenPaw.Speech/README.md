# QwenPaw.Speech

This .NET 11 adapter implements [`ISipSpeech`](../QwenPaw.Telephony/SipAudio.cs) for a trusted local SIP gateway. It follows the [upstream speech lifecycle](../../../plugins/channel/sip/qwenpaw_channel_sip/platform.py) and [reply cleanup](../../../plugins/channel/sip/qwenpaw_channel_sip/helpers.py). Recognition uses [QwenPaw.Media](../QwenPaw.Media/README.md) with an existing whisper.cpp executable and model. Synthesis uses a selected local eSpeak NG or FFmpeg build. The adapter starts no listener, downloads no tools or weights and makes no service requests.

## Host integration

Enable the adapter only for an authorized speech route. Choose the trusted tools and weights by absolute path in the host. Constructing the adapter validates the settings without launching a process.

```csharp
using QwenPaw.Media;
using QwenPaw.Speech;
using QwenPaw.Telephony;

var whisper = new WhisperOptions(whisperPath, modelPath, Language: "en", TimeoutSeconds: 60);
var options = new SipSpeechOptions(whisper, espeakNgPath, Voice: "en-us").Validate();
ISipSpeech speech = new LocalSipSpeech(options);
using var channel = new SipChannel(access, speech: speech);
```

The host provides its existing `TelephonyAccess`, channel credentials and lifetime. Keep gateway authentication and caller authorization in the channel. The adapter receives only a call descriptor, signed mono PCM and completed replies. It never uses the caller's address, call ID or transcript as a filename, argument or configuration.

For FFmpeg with the Flite filter, explicitly select the backend and one of `awb`, `kal`, `kal16`, `rms` or `slt`. The available voices depend on the local build.

```csharp
var options = new SipSpeechOptions(whisper, ffmpegPath, SpeechBackend.FfmpegFlite, Voice: "slt");
ISipSpeech speech = new LocalSipSpeech(options);
```

| Setting | Default | Limits |
| --- | --- | --- |
| `Backend` | `EspeakNg` | Explicit `EspeakNg` or `FfmpegFlite`. No automatic switching. |
| `Voice` | `en` or `slt` | eSpeak voice names accept 1–48 ASCII letters, digits, hyphens, underscores and plus signs, starting with a letter or digit. |
| `Threshold` | 500 | 1–32,767 root mean square amplitude in signed PCM units. Tune to the input level and noise floor. |
| `SilenceMilliseconds` | 600 | 100–2,000 in 20 ms steps, shorter than the utterance limit. |
| `MaxUtteranceSeconds` | 20 | 1–30 seconds including the retained leading audio. Continuous speech splits at the limit. |
| `TimeoutSeconds` | 30 | 1–120 seconds for synthesis, including waiting for a worker. |
| `Whisper.TimeoutSeconds` | 300 | 1–300 seconds per recognition, including waiting for a worker. |

## Speech and interruption

- `RecognizeAsync` accepts arbitrary blocks of 8 kHz, signed 16-bit mono samples. It reassembles 20 ms frames, retains up to 160 ms of leading audio and signals the bridge to interrupt playback with an empty string after three consecutive frames over the threshold. Six voiced frames are needed to invoke recognition.
- Silence, a packet gap, the duration limit or the end of the stream closes an utterance. At most 200 ms of trailing silence is retained. The adapter interpolates to a mono 16 kHz WAV and calls local Whisper. It skips `[BLANK_AUDIO]` and `[silence]` markers and rejects transcripts over 65,536 characters. This energy detector has no echo cancellation or speaker identification. Configure echo suppression at the gateway.
- Each recognition stream owns its segmentation state and four queued events, including interruption markers. Backpressure pauses capture when the queue is full. A shared adapter allows one Whisper process and two synthesis processes at a time. The gateway's bounded queue can drop old packets under sustained overload. A custom audio producer should honor cancellation. Shutdown waits up to one second for capture to return and rejects late audio.
- `SynthesizeAsync` accepts up to 4,096 UTF-16 code units. It normalizes whitespace, removes emoji and supplementary-plane characters following the upstream helper, and rejects control characters and empty results. Text is staged privately as UTF-8 data. The FFmpeg filter expression and process arguments never contain reply text.
- eSpeak NG supplies signed mono 16-bit WAV at 8–48 kHz. A low-pass filter precedes resampling to 8 kHz. FFmpeg uses its local Flite source to emit 8 kHz signed little-endian PCM. Both paths validate and buffer up to 90 seconds of audio before returning blocks of at most 160 samples. The SIP channel frames and paces playback. Cancellation interrupts synthesis or stops further blocks.
- Native tools run without a shell in temporary working directories with a reduced environment. Cancellation stops active native work and temporary files are removed on completion. The executable runs with the host's operating-system permissions. Select trusted local files and protect them against replacement. A process crash or forced termination of the host can leave temporary data. Failures never switch to a remote recognizer or voice.

## Verification

Run `dotnet test tests/QwenPaw.Speech.Tests -c Release` from the `dotnet` directory. Tests use synthetic audio, private executable fixtures and in-memory streams. POSIX process fixtures run on Linux and macOS. No test places a call.

An optional offline round trip requires `QWENPAW_TEST_FFMPEG` pointing to an FFmpeg build with Flite and `QWENPAW_TEST_WHISPER_ASSETS` containing `build/bin/whisper-cli` or `whisper-cli.exe` and `ggml-tiny.en.bin`. It synthesizes a fixed phrase with the `slt` voice, frames it at telephone rate, transcribes it locally and checks two phrases. The eSpeak NG tests supply a controlled WAV stream through an executable fixture.
