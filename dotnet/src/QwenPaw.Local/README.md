# QwenPaw Local

The optional installer pins the [QwenPaw-Flash 2B Q4_K_M GGUF](https://huggingface.co/agentscope-ai/QwenPaw-Flash-2B-Q4_K_M/tree/18f17bf4a9f1be3897bc18758be512983206f89c) chosen by the [upstream local plugin](../../../plugins/provider/local-llamacpp/runtime-release.json) and the standard [llama.cpp b13866 server](https://github.com/ggml-org/llama.cpp/releases/tag/b13866). It supports local chat and tool requests. The upstream patched Piccolo decision runtime is separate.

## Host API

Constructing an installer or checking `IsInstalled` does no network I/O. Show `DownloadSize` to the user before starting installation. The model alone is 1,560,460,928 bytes. The client must allow HTTPS redirects to the release and model download hosts. Use a separate client without credentials.

```csharp
using QwenPaw.Local;
using QwenPaw.Providers;

using var downloads = new HttpClient(new SocketsHttpHandler { UseCookies = false });
var installer = new LocalModelInstaller(modelDirectory, downloads);
var progress = new Progress<LocalProgress>(p =>
    Console.WriteLine($"{p.Stage} {p.Fraction:P0}"));
var files = await installer.InstallAsync(progress, cancellationToken);

await using var server = await LocalModelServer.StartAsync(
    files, new LocalModelOptions(ContextSize: 8192, Threads: 4), cancellationToken);
using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false });
var loop = new AgentLoop(http);
var models = await loop.ListModelsAsync(server.Profile, cancellationToken);
```

- On later runs use `installer.Location` to start the installed pair. Launch verifies the pinned model and extracted bundle. Keep the server alive throughout all requests. Await disposal when switching models and at shutdown.
- To use a custom GGUF with the pinned runtime, call `await installer.InstallRuntimeAsync(modelPath, progress, cancellationToken)`. For an already trusted pair, construct `new LocalModelFiles(serverPath, modelPath)`. Explicit paths opt out of bundled hash checks. Choose an executable that supports the pinned build's startup arguments, loopback port zero, API key environment setting and readiness endpoints.
- The server binds to `127.0.0.1` on an operating-system-selected port. Its child process receives a fresh key. The profile only carries a short-lived lookup name. Its dedicated HTTP client disables redirects, cookies and proxies. Store the user's launch preferences and resolve a new profile after each restart.
- The managed local connection allows five minutes for the server to evaluate a long prompt before sending headers. The stream idle limit is two minutes. Cancellation remains active throughout. On Linux with `setpriv`, a dedicated thread starts the server and stays alive until it exits so retiring a worker thread cannot interrupt inference.
- Interrupting a download leaves a partial file for a verified range resume. Incorrect digests discard the partial file. Damaged installed bundles are moved to a sibling `.replaced-…` directory during a successful repair.
- `IsSupported` and `Platform` identify available automatic downloads. The pinned bundles cover Linux and Windows on x64 or ARM64, and macOS on Apple Silicon. Other platforms require a trusted server and model. This installer does not choose CUDA builds.

## Validation

From the `dotnet` directory, `dotnet test tests/QwenPaw.Local.Tests` exercises download recovery, cancellation, launch validation and archive boundaries. Two opt-in tests use local files only.

- Set `QWENPAW_TEST_LOCAL_ASSETS` to a writable directory with the model and your platform's release archive. Use the original release names. Linux x64 also accepts `llama.tar.gz`, and the model can be named `QwenPaw.gguf`. This check stages a temporary installation with about 1.7 GB of disk space, runs inference and removes it.
- Set `QWENPAW_TEST_RUNTIME_ARCHIVES` to a directory with all five original release archives to verify extraction and tamper detection. Run this check on Linux or macOS with symbolic links enabled. It may read the Linux x64 archive from the first directory.

The release manifest lives in [LocalModelFiles.cs](LocalModelFiles.cs). The installed hash is the SHA-256 of ordinal-sorted UTF-8 lines. Each line contains a selected filename, a tab, the lowercase file SHA-256 or `link:` followed by the relative target, and a line feed. [RuntimeArchive.cs](RuntimeArchive.cs) defines the selection and validates every alias before use.
