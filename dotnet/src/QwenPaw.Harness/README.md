# Codex CLI harness

`new CodexLoop()` implements `IAgentLoop` for the Codex provider. It starts a fresh
`codex exec` process for each model step. The owner selects the trusted installed
CLI with `CODEX_BINARY` or the normal executable search path. Sign in with the CLI.
`ListModelsAsync` returns the configured model without connecting to a service.

On Windows, the launcher checks absolute directories on `PATH` in order. It
looks for `codex.exe` and for the x64 or Arm64 native package alongside a
standard global npm `codex.cmd` and `@openai/codex/bin/codex.js` installation.
It also recognizes the older `vendor/<target>/codex/` layout. It never runs
the batch or PowerShell shim. Set `CODEX_BINARY` to the full path of a trusted
`codex.exe` for other layouts. An explicit path never falls back to another
installation. Both the login check and `exec` use this selection.

The CLI uses its existing sign-in through the user's home and `CODEX_HOME`.
Changing the executable alone keeps the same profile. The child receives an
allowlist of OS, home, path, temporary directory, localization, certificate,
proxy and XDG settings. HTTP and HTTPS proxy URLs carrying user information,
paths, queries or fragments are omitted. API keys, QwenPaw secrets, parent
Codex session identifiers, MCP settings and loader overrides are excluded.
The CLI is a trusted program running as the same OS user. These settings and
its read-only execution flags do not isolate an untrusted executable.

## Check an existing login

On an explicit user request, call the following method and display a localized
label for the returned `CodexLoginStatus`.

```csharp
var status = await new CodexLoop().CheckLoginStatusAsync(cancellationToken);
```

The check launches the same trusted executable directly with exactly
`login status`, a fresh private working directory, closed stdin and the
restricted environment described above. It never starts sign-in, calls a
model or reads the CLI's profile files itself. The CLI uses the owner's
existing profile. The result is a snapshot of local configuration and
provides no guarantee that a credential is valid or a model is available.

| Status | Meaning |
| --- | --- |
| `ChatGpt` | The CLI reports a ChatGPT login and exits successfully. |
| `ApiKey` | The CLI reports an API key configuration and exits successfully. |
| `SignedOut` | The CLI explicitly reports no login and exits with code 1. |
| `MissingCli` | The OS could not find the selected executable or its path. |
| `Inconclusive` | The check timed out, failed or returned an unrecognized or contradictory result. |

The parser recognizes the [current CLI status messages](https://github.com/openai/codex/blob/main/codex-rs/cli/src/login.rs)
and the [older API key format](https://github.com/openai/codex/blob/rust-v0.107.0/codex-rs/cli/src/login.rs).
Other login methods, mixed output and unexpected diagnostics are inconclusive.
Each redirected output stream has a 4 KiB limit. Temporary byte buffers are
cleared, and the enum carries no CLI output, account identifiers or errors.
The deadline is 10 seconds with up to one second for pipe cleanup after a
termination request. Caller cancellation throws `OperationCanceledException`.
The harness attempts to terminate the process tree and remove the temporary
directory on every exit.

## Context and tools

The host supplies the approved tool definitions, an execution callback and
optionally `TurnRequest.RefreshContext`. The harness asks for the current
history with `false` at each step. An explicit [context window failure](https://github.com/openai/codex/blob/main/codex-rs/protocol/src/error.rs)
before assistant output triggers one `true` request for that step. A retry
requires nonempty history with a smaller combined UTF-8 prompt and image byte
count. This comparison approximates context usage. The host should
preserve the current request and completed tool results in the new context.
The harness ignores error phrases in stderr, tool outputs and generated text.

QwenPaw owns tool authorization and execution. The caller should persist each
assistant tool request and its corresponding result as they arrive. A callback
that returns after cancellation still produces its result event before the
loop stops. The harness never retries a completed callback. It accepts a
tool request only after the [JSONL event stream](https://github.com/openai/codex/blob/main/codex-rs/exec/src/exec_events.rs)
contains one final structured reply followed by a successful turn and the
process exits successfully. Native CLI tool events are rejected.

## Limits

Each process may write up to 16 MiB of standard output in 8,192 records of
at most 2 MiB each, plus 2 MiB of discarded stderr. Answers are limited to
1,048,576 UTF-16 code units and tool argument objects to 524,288. Supply a
cancellation token for the overall turn deadline. A terminal event, stdout EOF
or process exit starts a 10-second shutdown grace period. Cancellation or
protocol failure attempts to terminate the process tree. Each attempt removes
its temporary schema and images on exit. Returned diagnostics exclude raw CLI
output, filenames and nested process errors.

The offline tests in `QwenPaw.Host.Tests/CodexHarnessTests.cs` and
[`QwenPaw.Harness.Tests`](../../tests/QwenPaw.Harness.Tests/) exercise the
parsers directly on every platform and run disposable shell fixtures on Unix.
They use synthetic home directories and never invoke the installed CLI.
