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

## Owner-selected GGUF library

`LocalModelLibrary` keeps references to trusted, standalone GGUF files on the owner's machine. Registering, listing, validating, launching and forgetting a reference do not download, copy, rename or delete the original weights. Runtime installation is a separate, explicit action. Neither this library nor its installer reads environment overrides for custom model and executable pairs.

```csharp
var library = new LocalModelLibrary(installer);
var entry = await library.RegisterAsync("my-model", absolutePath,
    expectedSha256: publisherSha256, progress: progress, cancellationToken: cancellationToken);

// Show library.RuntimeDownloadSize before the owner explicitly requests a runtime install.
if (installRequested && !library.IsRuntimeInstalled)
    await library.InstallRuntimeAsync(entry.Alias, progress, cancellationToken);

var selected = library.Files(entry.Alias, entry.Revision);
await using var server = await LocalModelServer.StartAsync(selected,
    new LocalModelOptions(Model: entry.Alias), cancellationToken);
```

- Only accept an explicit file selection from the owner. Use an absolute, normalized `.gguf` path on trusted local storage. UNC and device paths, Windows network drives, links, reparse points, named shards and files inside the managed runtime directory are rejected. Unix mounts are controlled by the operating system. Supply a trusted publisher's full hexadecimal `expectedSha256` when available. Omitting it trusts the selected contents on first registration. The computed `Sha256` is lowercase. `LocalModelInstaller.FlashSha256` identifies the pinned Flash weights regardless of filename.
- Choose up to 128 distinct aliases. An alias has 1–48 lowercase ASCII letters or digits with optional single hyphens between groups. The names `qwenpaw-local`, `flash` and `piccolo` are reserved. Each registration receives a fresh `Revision`, including when the same file and alias are registered again. Duplicate aliases never replace an existing reference.
- `List()` and `Get(alias)` return metadata without opening model files. Missing aliases raise `KeyNotFoundException` from `Get`. Use `await library.ValidateAsync(alias, progress, cancellationToken)` for a fresh format and full SHA-256 check. A missing file, changed digest, unsafe path or stale revision stops the operation. `IsRuntimeInstalled` is only a quick presence check.
- Save the selected alias and revision in host settings. Obtain fresh launch plans with `Files(alias, expectedRevision)`. Pass the returned object directly to `LocalModelServer.StartAsync`. Serializing the paths or rebuilding `LocalModelFiles` manually drops the in-memory registration and runtime guards. With no options, the registered alias becomes the server alias. Launch validates the registration, model and complete pinned runtime, keeps the model handle open through startup, and checks the path and registration again before exposing the server. No custom executable can be selected through a library entry.
- Stop the running server before switching models or revoking a selection. `Forget(alias, expectedRevision)` removes only the reference and returns false for a missing alias. A mismatched revision raises `InvalidOperationException`. A moved or missing source can still be forgotten. Re-register a moved or deliberately changed file after the owner reviews it.
- The private `gguf-library.json` manifest and `.gguf-library.lock` belong to this machine's models directory. Keep both out of portable profiles. Keep that directory and the model files under the owner's control. A checksum detects content changes but cannot guarantee provenance or prevent a concurrent local writer from changing a path while a separate native process opens it.

The bounded reader accepts little-endian GGUF v2/v3 with a model architecture, known on-disk GGML tensor types and a complete aligned payload. It checks metadata, tensor shapes, quantization block sizes, offsets and lengths. It rejects split models, adapters, projectors, unknown layouts, headers over 256 MiB, more than 65,536 metadata fields or more than 262,144 tensors. The native runtime still determines model architecture support and available memory. Structural validation cannot make untrusted weights safe.

## Managed Piccolo decisions

The optional [Piccolo installer](PiccoloInstaller.cs) pins the [upstream `piccolo-v1` runtime](../../../plugins/provider/local-llamacpp/PICCOLO.md) and [Piccolo-4B Q4_K_M weights](https://huggingface.co/agentscope-ai/Piccolo-4B-Q4_K_M/tree/f59bb3818035bf8d5ec812c7a7022d9b03985f12). The model is 2,708,805,184 bytes. The separately verified runtime is about 11–28 MB. The six supported packages are Linux and Windows CPU and macOS Metal, each on x64 and ARM64. The complete flat archive contents, including the runtime identity metadata, are checked at install and launch.

Show `IsSupported`, `Platform` and `DownloadSize` before starting an explicit installation. Use a dedicated download client without credentials. If the user already has these exact weights, `InstallRuntimeAsync(modelPath, progress, cancellationToken)` verifies them in place before downloading only the runtime. Retain the returned paths for later launches. `IsInstalled` checks the default installation paths only.

```csharp
using QwenPaw.Decisions;
using QwenPaw.Local;

using var downloads = new HttpClient(new SocketsHttpHandler { UseCookies = false });
var installer = new PiccoloInstaller(modelDirectory, downloads);
var files = await installer.InstallAsync(progress, cancellationToken);

await using var server = await PiccoloServer.StartAsync(
    files, threads: 2, cancellationToken: cancellationToken, contextSize: 2048);
using var decisions = new DecisionClient(new DecisionOptions(
    PiccoloServer.Model, ReviewEnabled: true, ReviewTimeoutSeconds: 300,
    CompactionEnabled: true, CompactionTimeoutSeconds: 300), server.SendAsync);
```

- Start an installed pair with `installer.Location` or `new LocalModelFiles(serverPath, modelPath)`. Piccolo requires the pinned model and the complete matching platform runtime even for explicit paths. Starting the service never downloads files.
- This process has its own ephemeral IPv4 loopback port and per-launch key. Startup checks that anonymous discovery fails and authenticated discovery reports `agentscope-ai/Piccolo-4B-Q4_K_M` with only the `decisions` output modality. The private key stays in the child environment and the service's HTTP client. The host needs no credential variable or URL.
- Piccolo uses one slot and equal context, batch and microbatch sizes. A 2,048-token context is the default. Choose 512–8,192 tokens according to available memory and workload. Prompt caching and context shifting are disabled. Oversized requests can fail, so preserve normal Scroll and tool approval checks.
- Reuse one [decision client](../QwenPaw.Decisions/README.md) per service. Model evaluation on CPU can take minutes. The transport honors cancellation, limits each exchange to ten minutes, allows up to 128 KiB per JSON request and 64 KiB per response, and disables proxies, cookies, compression and redirects. The client applies its own shorter deadlines and validates the answers. Dispose it before stopping the process.
- Use a private, trusted installation directory. Checksums detect changed contents. They cannot isolate the process from another local account with write access to the installation or host profile.

## Validation

From the `dotnet` directory, `dotnet test tests/QwenPaw.Local.Tests` exercises download recovery, cancellation, launch validation, archive boundaries and synthetic SystemOne exchanges. Four opt-in tests use local files only.

- Set `QWENPAW_TEST_LOCAL_ASSETS` to a writable directory with the model and your platform's release archive. Use the original release names. Linux x64 also accepts `llama.tar.gz`, and the model can be named `QwenPaw.gguf`. This check stages a temporary installation with about 1.7 GB of disk space, runs inference and removes it.
- Set `QWENPAW_TEST_RUNTIME_ARCHIVES` to a directory with all five original release archives to verify extraction and tamper detection. Run this check on Linux or macOS with symbolic links enabled. It may read the Linux x64 archive from the first directory.
- Set `QWENPAW_TEST_PICCOLO_ARCHIVES` to a directory containing all six [Piccolo packages](PiccoloInstaller.cs) under their published names. Missing packages are also sought under `QWENPAW_TEST_PICCOLO_ASSETS`.
- Set `QWENPAW_TEST_PICCOLO_ASSETS` to a directory with the matching runtime archive and either `Piccolo-4B-Q4_K_M.gguf` or `Piccolo-4B.gguf`. This check starts the server with warmup disabled, verifies health and model discovery, and shuts down without evaluating a prompt or copying the model.

The release manifest lives in [LocalModelFiles.cs](LocalModelFiles.cs). The installed hash is the SHA-256 of ordinal-sorted UTF-8 lines. Each line contains a selected filename, a tab, the lowercase file SHA-256 or `link:` followed by the relative target, and a line feed. [RuntimeArchive.cs](RuntimeArchive.cs) defines the selection and validates every alias before use.
