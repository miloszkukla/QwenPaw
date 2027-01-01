# Codex CLI harness

`new CodexLoop()` implements `IAgentLoop` for the Codex provider. It starts a fresh
`codex exec` process for each model step. The owner selects the trusted installed
CLI with `CODEX_BINARY` or the normal executable search path. Sign in with the CLI.
`ListModelsAsync` returns the configured model without connecting to a service.

The CLI uses its existing sign-in through the user's home and `CODEX_HOME`.
Changing the executable alone keeps the same profile. The child receives an
allowlist of OS, home, path, temporary directory, localization, certificate,
proxy and XDG settings. HTTP and HTTPS proxy URLs carrying user information,
paths, queries or fragments are omitted. API keys, QwenPaw secrets, parent
Codex session identifiers, MCP settings and loader overrides are excluded.
The CLI is a trusted program running as the same OS user. These settings and
its read-only execution flags do not isolate an untrusted executable.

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

The offline tests in `QwenPaw.Host.Tests/CodexHarnessTests.cs` exercise the
parser directly on every platform and run disposable shell fixtures on Unix.
They use synthetic home directories and never invoke the installed CLI.
