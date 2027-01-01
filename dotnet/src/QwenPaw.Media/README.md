# QwenPaw.Media

This .NET 11 library implements the [upstream memory embedding settings](../../../src/qwenpaw/agents/memory/embedding_model.py) and [voice transcription workflow](../../../src/qwenpaw/agents/utils/audio_transcription.py). The host enables each feature by constructing its client. Construction sends no requests. Leave both clients unset for offline keyword search and unmodified voice attachments.

## Memory search

```csharp
using QwenPaw.Media;
using QwenPaw.Memory;
using QwenPaw.Workspace;

var options = new EmbeddingOptions(EmbeddingBackend.OpenAI,
    baseUrl, modelName, Dimensions: 768, KeyVariable: "PAW_EMBEDDING_KEY");
var embeddings = new EmbeddingClient(options);
EmbeddingCheck status = await embeddings.CheckAsync(cancellationToken);
if (status.Success)
{
    var memory = new MemoryService(new WorkspaceService(agentRoot), embed: embeddings.EmbedAsync);
    var hits = await memory.SearchAsync(query, cancellationToken: cancellationToken);
}
```

Set `Dimensions` to the vector size the selected model actually returns. `CheckAsync` embeds a fixed short probe and reports elapsed time, success and actual dimensions where available. To change models, recreate the memory service to avoid reusing vectors from a different model. Configured embeddings send the query and relevant passages to the selected endpoint. Enable this only for an authorized workspace and trusted endpoint.

| Backend | Base URL and request format |
| --- | --- |
| [OpenAI](https://developers.openai.com/api/docs/guides/embeddings) | A root URL uses `/v1/embeddings`. A path is an explicit API prefix or the full embeddings URL. Only this backend supports `UseDimensions: true`. |
| [DashScope](https://www.alibabacloud.com/help/en/model-studio/text-embedding-synchronous-api) | Use the regional root, `/api/v1` or `/compatible-mode/v1`. Sends native `input.texts`. |
| [DashScopeMultimodal](https://www.alibabacloud.com/help/en/model-studio/multimodal-embedding-api-reference) | Same regional base. Embeds memory text through `input.contents`. |
| [Gemini](https://aistudio.google.com/api-reference/embeddings/embed-content) | Root defaults to `/v1beta`. Supports `/v1` and model IDs with or without the `models/` prefix. |
| [Ollama](https://docs.ollama.com/api/embed) | Use the server root or `/api`. Sends to `/api/embed` with truncation disabled. |

`EmbedManyAsync` accepts one to ten strings within the configured length. Provider-specific model limits may be lower. Indexed responses are restored to input order. Missing, duplicate, nonfinite or incorrectly sized vectors fail the request. The [memory service](../QwenPaw.Memory/README.md) can fall back to keyword ranking.

## Voice attachments

The [microphone recorder](Microphone.md) supplies a bounded in-memory PCM WAV. After user confirmation, `TranscribeWavAsync` accepts its byte array. Keep the buffer unchanged until the call completes and clear it afterwards. The desktop closes the device before offering transcription. A remote endpoint receives the recording only after the user chooses **Upload and transcribe**.

Choose one backend explicitly. The HTTP client sends the selected recording to an [OpenAI-compatible transcription service](https://developers.openai.com/api/docs/guides/speech-to-text) as a multipart upload with a generated filename. A root URL selects `/v1/audio/transcriptions`. A path is an explicit API prefix or the full transcription URL.

```csharp
var remote = new TranscriptionClient(new TranscriptionOptions(
    baseUrl, modelName, KeyVariable: "PAW_TRANSCRIPTION_KEY", Language: "en"));
string transcript = await remote.TranscribeAsync(attachment, cancellationToken);
```

The local client runs a host-selected [whisper.cpp CLI](https://github.com/ggml-org/whisper.cpp/blob/v1.9.6/examples/cli/README.md) with an existing model. Specify trusted absolute paths. It downloads no binaries or weights. A missing executable or failed recognition never switches to a hosted backend.

```csharp
var local = new TranscriptionClient(new WhisperOptions(
    whisperExecutable, whisperModelPath, Language: "auto", Ffmpeg: ffmpegExecutable));
string transcript = await local.TranscribeFileAsync(selectedAbsolutePath, cancellationToken);
```

Both clients accept a `QwenPaw.Core.Attachment` through `TranscribeAsync` or a host-selected absolute file path through `TranscribeFileAsync`. Keep file selection under host control. The maximum encoded audio file size before Base64 conversion is 24 MB. Supported containers are WAV, MP3, FLAC, OGG, WebM, M4A and AAC, subject to the backend's decoder. A 16 kHz WAV works directly with whisper.cpp. WebM, M4A and AAC require a trusted FFmpeg executable for local processing. When supplied, it converts all inputs to mono PCM and rejects audio over 30 minutes. Native processes use an isolated temporary directory and a limited environment. Cancellation stops the process tree and cleans up audio.

## Boundaries and verification

- HTTP clients use HTTPS or loopback HTTP. They do not inherit cookies or proxies, follow redirects or replay failed uploads. Set `KeyVariable` to an environment variable name. Leave it unset for anonymous endpoints. The key is resolved per call and sent via an authorization header or Gemini's API key header.
- JSON responses are limited to 2 MiB. A linked timeout covers each complete operation, including streamed reads. Caller cancellation propagates. The timeout range is 1–300 seconds. Failed calls omit provider bodies and native diagnostics.
- From the `dotnet` directory run `dotnet test tests/QwenPaw.Media.Tests`. HTTP protocol tests use local fixtures. The memory integration test supplies a controlled vector to the real search service.
- Two optional Linux speech checks use `QWENPAW_TEST_WHISPER_ASSETS` containing `build/bin/whisper-cli`, `ggml-tiny.en.bin`, `speech.wav` and `speech.webm`. Set `QWENPAW_TEST_FFMPEG` to the FFmpeg binary for WebM. The test phrase is “Today is Monday. The meeting starts at nine in the morning. Please bring the blue book.” Use a mono 16 kHz WAV and an Opus WebM recording.
- A local manual check used llama.cpp b13866 with [Nomic Embed Text v1.5 Q4_K_M](https://huggingface.co/nomic-ai/nomic-embed-text-v1.5-GGUF/tree/0188c9bf409793f810680a5a431e7b899c46104c), `--offline --embeddings --pooling mean`, a loopback listener and a temporary API key. Configure the OpenAI transport with 768 dimensions and the server's model alias. The service returned a valid probe vector and a three-item batch. A search for “kitten” ranked a note about a cat above an unrelated financial note without a keyword match.
