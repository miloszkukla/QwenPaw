using System.Diagnostics;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Harness;

namespace QwenPaw.Host.Tests;

public sealed class CodexHarnessTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly ProviderProfile Provider = new("codex", "Codex", ProviderKind.Codex, "",
        "model-fixture", ReasoningEffort: "high", ServiceTier: "fast");
    private static readonly ToolDefinition Tool = new("sample", "Synthetic tool", """{"type":"object"}""");
    private static readonly TurnRequest Request = new(Provider, [new(Role.User, "original")], [Tool]);

    private const string Secret = "PRIVATE_FIXTURE";
    private const string Overflow = """{"type":"turn.failed","error":{"code":"context_length_exceeded"}}""";
    private const string Completed = """{"type":"turn.completed","usage":{"input_tokens":11,"output_tokens":4,"cached_input_tokens":3}}""";
    private const string Failure = """{"type":"turn.failed","error":{"message":"PRIVATE_FIXTURE"}}""";
    private const string Error = """{"type":"error","message":"Codex ran out of room in the model's context window. PRIVATE_FIXTURE"}""";
    private static string Message(string answer = "OK", string tool = "", string arguments = "") =>
        Item(JsonSerializer.Serialize(new { answer, tool, arguments }));
    private static string Item(string text, string? phase = "final_answer") =>
        JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", phase, text } });
    private static string Answer => Message() + "\n" + Completed;
    private static string Call => Message("", Tool.Name, """{"n":1}""") + "\n" + Completed;

    [Fact]
    public async Task IsolatedCliPreservesSignedInPathsFlagsMediaAndUsage()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Reply(1, """
            {"type":"thread.started","thread_id":"synthetic"}
            {"type":"turn.started"}
            {"type":"item.completed","item":{"type":"error","message":"Synthetic warning"}}
            {"type":"item.completed","item":{"type":"reasoning","text":"PRIVATE_FIXTURE"}}
            {"type":"item.completed","item":{"type":"agent_message","phase":"commentary","text":"PRIVATE_FIXTURE"}}
            """ + "\n" + Answer);
        var question = new ChatMessage(Role.User, "current", Attachments:
        [
            new("readme.md", "text/plain", Convert.ToBase64String("text fixture"u8)),
            new("../../ignored.png", "image/png", Convert.ToBase64String("image fixture"u8))
        ]);
        var old = new ChatMessage(Role.User, "earlier", Attachments: [new("earlier.png", "image/png", "YWJj")]);
        await fixture.RunAsync(Request with { History = [old, question] }, Token);
        Assert.Equal(1, fixture.Attempts);
        Assert.Equal("OK", Assert.Single(fixture.Events, e => e.Kind == TurnEventKind.Text).Text);
        var usage = Assert.Single(fixture.Events, e => e.Kind == TurnEventKind.Usage);
        Assert.Equal(new TokenUsage(11, 4, 3), usage.Usage);
        Assert.Equal(Provider, usage.ActiveProvider);
        Assert.Equal("OK", Assert.Single(fixture.Messages).Text);
        var directory = fixture.WorkingDirectory(1);
        var arguments = await File.ReadAllLinesAsync(fixture.FileName("args-1"), Token);
        var image = Assert.Single(arguments, arg => arg.EndsWith(".png", StringComparison.Ordinal));
        Assert.Equal(directory, Path.GetDirectoryName(image));
        Assert.DoesNotContain("ignored", image);
        Assert.Equal(new[]
        {
            "exec", "--ephemeral", "--ignore-user-config", "--ignore-rules", "--no-read-memories", "--no-subagents",
            "--web-search", "disabled", "--sandbox", "read-only", "--skip-git-repo-check", "--output-schema",
            Path.Combine(directory, "response.schema.json"), "--json", "--model", Provider.Model,
            "--disable", "apps", "--disable", "plugins", "--disable", "multi_agent_v2", "--disable", "shell_tool",
            "--disable", "unified_exec", "--disable", "code_mode", "--effort", "high", "--service-tier", "fast",
            "--image", image, "-"
        }, arguments);
        Assert.Contains("text fixture", fixture.Prompt(1));
        Assert.Equal("image fixture", await File.ReadAllTextAsync(fixture.FileName("image-1"), Token));
        Assert.False(Directory.Exists(directory));
    }

    [Fact]
    public async Task ScrollCanRecoverOnceAtEachStepAndNeverReplaysTheCallback()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Reply(1, Error + "\n" + Overflow, 1);
        fixture.Reply(2, Call);
        fixture.Reply(3, Overflow, 1);
        fixture.Reply(4, Answer);
        List<bool> refresh = [];
        Task<IReadOnlyList<ChatMessage>> Refresh(bool recover, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            refresh.Add(recover);
            List<ChatMessage> history = [new(Role.User, recover ? "short" : "long history")];
            history.AddRange(fixture.Messages);
            return Task.FromResult<IReadOnlyList<ChatMessage>>(history);
        }
        await fixture.RunAsync(Request with { RefreshContext = Refresh, MaxSteps = 2 }, Token);
        Assert.Equal([false, true, false, true], refresh);
        Assert.Equal(4, fixture.Attempts);
        Assert.Equal(2, fixture.Events.Count(e => e.Text == "Retrying with a shorter context…"));
        Assert.Equal(2, fixture.Events.Count(e => e.Kind == TurnEventKind.Usage));
        Assert.Equal(1, fixture.Calls);
        var call = Assert.Single(fixture.Messages[0].ToolCalls!);
        Assert.Equal("""{"n":1}""", call.Arguments);
        var result = fixture.Messages[1];
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.Equal(Tool.Name, result.ToolName);
        Assert.Null(result.ToolCalls);
        Assert.Equal("OK", fixture.Messages[2].Text);
        Assert.Contains("long history", fixture.Prompt(1));
        Assert.Contains("short", fixture.Prompt(2));
        Assert.DoesNotContain("receipt", fixture.Prompt(2));
        Assert.Contains("receipt", fixture.Prompt(3));
        Assert.Contains("receipt", fixture.Prompt(4));
        Assert.Contains(call.Id, fixture.Prompt(4));
        Assert.DoesNotContain("long history", fixture.Prompt(4));
    }

    [Theory]
    [InlineData("same", 1, 1)]
    [InlineData("larger", 1, 1)]
    [InlineData("empty", 1, 1)]
    [InlineData("missing", 1, 0)]
    [InlineData("shorter", 2, 1)]
    [InlineData("smaller-image", 2, 1)]
    [InlineData("larger-image", 1, 1)]
    public async Task RetryRequiresAnActualReductionInTheSerializedInput(string scenario, int attempts, int recoveries)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Reply(1, Overflow, 1);
        fixture.Reply(2, Overflow, 1);
        int recovered = 0;
        Task<IReadOnlyList<ChatMessage>> Refresh(bool recover, CancellationToken token)
        {
            if (recover) recovered++;
            if (recover && scenario == "empty") return Task.FromResult<IReadOnlyList<ChatMessage>>([]);
            var text = !recover ? "original" : scenario switch
            {
                "larger" => "original extended",
                "shorter" or "larger-image" => "short",
                _ => "original"
            };
            var bytes = (scenario, recover) switch
            {
                ("smaller-image", false) or ("larger-image", true) => new byte[1024],
                _ => new byte[1]
            };
            return Task.FromResult<IReadOnlyList<ChatMessage>>([new(Role.User, text,
                Attachments: [new("capture.jpg", "image/jpeg", Convert.ToBase64String(bytes))])]);
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            fixture.RunAsync(Request with { RefreshContext = scenario == "missing" ? null : Refresh }, Token));
        Assert.Contains("context window", error.Message);
        Assert.Equal(recoveries, recovered);
        Assert.Equal(attempts, fixture.Attempts);
        Assert.Empty(fixture.Messages);
        Assert.Equal(0, fixture.Calls);
    }

    [Theory]
    [InlineData("fatal")]
    [InlineData("contradictory")]
    [InlineData("unrelated-code")]
    [InlineData("quoted")]
    [InlineData("malformed")]
    [InlineData("stderr")]
    [InlineData("partial-answer")]
    [InlineData("partial-tool")]
    [InlineData("final-then-failed")]
    [InlineData("duplicate-final")]
    [InlineData("nonzero-success")]
    [InlineData("no-terminal")]
    [InlineData("no-answer")]
    [InlineData("oversized-line")]
    [InlineData("oversized-stderr")]
    public async Task FailuresDoNotTriggerRecoveryOrDispatchOrLeakDiagnostics(string scenario)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        var output = scenario switch
        {
            "fatal" => Failure,
            "contradictory" => Error + "\n" + Failure,
            "unrelated-code" => """{"type":"turn.failed","error":{"code":"auth","message":"context length exceeded"}}""",
            "quoted" => """{"type":"turn.failed","error":{"message":"Unexpected data PRIVATE_FIXTURE: context length exceeded"}}""",
            "malformed" => """{"type":"PRIVATE_FIXTURE","arguments":""",
            "stderr" => "",
            "partial-answer" => Message(Secret) + "\n" + Overflow,
            "partial-tool" => Message("", Tool.Name, "{}") + "\n" + Overflow,
            "final-then-failed" => Call + "\n" + Overflow,
            "duplicate-final" => Message(Secret) + "\n" + Call,
            "nonzero-success" => Call,
            "no-terminal" => Message("", Tool.Name, "{}"),
            "no-answer" => Completed,
            _ => Answer
        };
        fixture.Reply(1, output, scenario is "fatal" or "unrelated-code" or "stderr" or "nonzero-success" ? 1 : 0);
        if (scenario.StartsWith("oversized", StringComparison.Ordinal))
            fixture.BeforeInput = "head -c 2200000 /dev/zero " + (scenario == "oversized-stderr" ? ">&2" : "") + "\nexec /bin/sleep 120";
        List<bool> refresh = [];
        Task<IReadOnlyList<ChatMessage>> Refresh(bool recover, CancellationToken token)
        {
            refresh.Add(recover);
            return Task.FromResult<IReadOnlyList<ChatMessage>>([new(Role.User, recover ? "short" : new string('a', 150000))]);
        }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => fixture.RunAsync(Request with { RefreshContext = Refresh }, Token));
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.DoesNotContain(fixture.FileName(""), error.ToString());
        Assert.Equal([false], refresh);
        Assert.Equal(1, fixture.Attempts);
        Assert.Equal(0, fixture.Calls);
        Assert.Empty(fixture.Messages);
        Assert.All(fixture.Events, e => Assert.Equal(TurnEventKind.Status, e.Kind));
    }

    [Fact]
    public async Task CancellationWhileWritingABlockedPromptKillsTheChildAndRemovesTheWorkingDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture { BeforeInput = "echo $$ > \"$HOME/pid\"\nexec /bin/sleep 120" };
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var run = fixture.RunAsync(Request with { History = [new(Role.User, new string('x', 500000))] }, cancellation.Token);
        var path = fixture.FileName("pid");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (!File.Exists(path) || new FileInfo(path).Length == 0) await Task.Delay(10, timeout.Token);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(TimeSpan.FromSeconds(5), Token));
        var pid = int.Parse(await File.ReadAllTextAsync(path, Token));
        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        Assert.False(Directory.Exists(fixture.WorkingDirectory(1)));
        Assert.Empty(fixture.Messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationAtTheToolBoundaryPreservesExactlyTheActualOutcome(bool after)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Reply(1, Call);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (after) fixture.OnExecute = cancelled.Cancel;
        else fixture.OnMessage = cancelled.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunAsync(Request, cancelled.Token));
        Assert.Equal(1, fixture.Attempts);
        Assert.Equal(after ? 1 : 0, fixture.Calls);
        Assert.Equal(after ? 2 : 1, fixture.Messages.Count);
        if (after) Assert.Equal("receipt", fixture.Messages[1].Text);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("step-limit")]
    [InlineData("flag")]
    [InlineData("missing-executable")]
    public async Task ToolAndCliValidationFailBeforeExecutingAnyCallback(string scenario)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Reply(1, Call);
        if (scenario == "missing-executable") fixture.Executable = fixture.FileName(Secret);
        var request = scenario switch
        {
            "unavailable" => Request with { Tools = [] },
            "step-limit" => Request with { MaxSteps = 1 },
            "flag" => Request with { Provider = Provider with { Model = "--help" } },
            _ => Request
        };
        var error = await Record.ExceptionAsync(() => fixture.RunAsync(request, Token));
        Assert.NotNull(error);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Secret, error.ToString());
        Assert.Equal(scenario is "flag" or "missing-executable" ? 0 : 1, fixture.Attempts);
        Assert.Equal(0, fixture.Calls);
        Assert.Empty(fixture.Messages);
    }

    [Theory]
    [InlineData("context_length_exceeded")]
    [InlineData("context_window_exceeded")]
    [InlineData("contextWindowExceeded")]
    [InlineData("ContextWindowExceeded")]
    public async Task TypedOverflowIsRecognizedOnlyInFailureEvents(string code)
    {
        var failure = JsonSerializer.Serialize(new { type = "turn.failed", error = new { code } });
        Assert.Null(await ParseAsync(failure));
        var answer = await ParseAsync(Message(failure) + "\n" + Completed);
        Assert.Equal(failure, answer?.Answer);
    }

    [Theory]
    [InlineData("Codex ran out of room in the model's context window. Start over.")]
    [InlineData("Your input exceeds the context window of this model.")]
    [InlineData("This model's maximum context length is 1000 tokens.")]
    [InlineData("context length exceeded")]
    [InlineData("context_length_exceeded")]
    [InlineData("context_window_exceeded")]
    [InlineData("context window exceeded.")]
    public async Task LegacyCliOverflowMessagesAreRecognized(string message)
    {
        var failure = JsonSerializer.Serialize(new { type = "turn.failed", error = new { message } });
        Assert.Null(await ParseAsync(failure, 1));
        Assert.Null(await ParseAsync(Error, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ParseAsync(Error));
    }

    [Fact]
    public async Task HandlesFramingAcrossPipeReadsAndLegacyFinalMessages()
    {
        var text = new string('a', 40000) + " 🍊";
        var value = JsonSerializer.Serialize(new { answer = text, tool = "", arguments = "{}" });
        var legacy = JsonSerializer.Serialize(new { type = "item.completed", item = new { type = "agent_message", text = value } });
        var result = await ParseAsync("\uFEFF\r\n" + legacy + "\r\n\r\n" + Completed);
        Assert.Equal(text, result?.Answer);
        Assert.Equal(new TokenUsage(11, 4, 3), result?.Usage);
    }

    [Theory]
    [InlineData("native-action")]
    [InlineData("duplicate-terminal")]
    [InlineData("extra-fields")]
    [InlineData("duplicate-fields")]
    [InlineData("duplicate-arguments")]
    [InlineData("invalid-arguments")]
    [InlineData("ambiguous-response")]
    [InlineData("oversized-answer")]
    [InlineData("oversized-arguments")]
    [InlineData("negative-usage")]
    [InlineData("too-many-events")]
    [InlineData("aggregate-size")]
    public async Task RejectsInvalidAndOversizedJsonl(string scenario)
    {
        var source = scenario switch
        {
            "native-action" => """{"type":"item.started","item":{"type":"command_execution"}}""" + "\n" + Answer,
            "duplicate-terminal" => Answer + "\n" + Completed,
            "extra-fields" => Item("""{"answer":"","tool":"sample","arguments":"{}","extra":"untrusted"}""") + "\n" + Completed,
            "duplicate-fields" => Item("""{"answer":"ok","answer":"extra","tool":"","arguments":""}""") + "\n" + Completed,
            "duplicate-arguments" => Message("", Tool.Name, """{"n":1,"n":2}""") + "\n" + Completed,
            "invalid-arguments" => Message("", Tool.Name, "[]") + "\n" + Completed,
            "ambiguous-response" => Message("answer", Tool.Name, "{}") + "\n" + Completed,
            "oversized-answer" => Message(new string('a', 1024 * 1024 + 1)) + "\n" + Completed,
            "oversized-arguments" => Message("", Tool.Name, "{ " + new string(' ', 512 * 1024) + "}") + "\n" + Completed,
            "negative-usage" => Message() + "\n" + Completed.Replace(":11", ":-1"),
            "too-many-events" => string.Concat(Enumerable.Repeat("""{"type":"item.completed","item":{"type":"reasoning"}}""" + "\n", 8192)) + Answer,
            _ => string.Concat(Enumerable.Repeat(Item(new string('a', 1000000), "commentary") + "\n", 17)) + Answer
        };
        var error = await Record.ExceptionAsync(() => ParseAsync(source));
        Assert.True(error is InvalidDataException or JsonException);
    }

    private static async Task<CodexLoop.StepResult?> ParseAsync(string source, int exitCode = 0)
    {
        var events = new CodexLoop.CodexEvents();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(source));
        await events.ReadAsync(stream, () => { }, Token);
        return events.Complete(exitCode, true);
    }

    [Fact]
    public async Task CancellingRecoveryNeverStartsAnotherProcess()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Reply(1, Overflow, 1);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var refresh = new List<bool>();
        Task<IReadOnlyList<ChatMessage>> Refresh(bool recover, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            refresh.Add(recover);
            if (recover) cancelled.Cancel();
            return Task.FromResult<IReadOnlyList<ChatMessage>>([new(Role.User, recover ? "short" : "original")]);
        }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.RunAsync(Request with { RefreshContext = Refresh }, cancelled.Token));
        Assert.Equal([false, true], refresh);
        Assert.Equal(1, fixture.Attempts);
        Assert.Empty(fixture.Messages);
        Assert.Equal(0, fixture.Calls);
    }

    [Fact]
    public async Task ASecondStepWithoutScrollIncludesTheBoundCallbackAndUsesAFreshDirectory()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Reply(1, Call);
        fixture.Reply(2, Answer);
        await fixture.RunAsync(Request, Token);
        Assert.Equal(1, fixture.Calls);
        Assert.Equal(2, fixture.Attempts);
        var call = Assert.Single(fixture.Messages[0].ToolCalls!);
        var input = fixture.Prompt(2);
        Assert.Contains("receipt", input);
        Assert.Contains(call.Id, input);
        Assert.DoesNotContain("wrong", input);
        Assert.DoesNotContain(fixture.WorkingDirectory(1), input);
        Assert.NotEqual(fixture.WorkingDirectory(1), fixture.WorkingDirectory(2));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw fake codex ");
        public List<TurnEvent> Events { get; } = [];
        public List<ChatMessage> Messages { get; } = [];
        public string BeforeInput { get; set; } = "";
        public Action? OnMessage { get; set; }
        public Action? OnExecute { get; set; }
        public string? Executable { get; set; }
        public int Calls { get; private set; }
        public int Attempts => Directory.GetFiles(_root.FullName, "directory-*").Length;
        public string FileName(string name) => Path.Combine(_root.FullName, name);
        public string Prompt(int attempt) => File.ReadAllText(FileName($"prompt-{attempt}"));
        public string WorkingDirectory(int attempt) => File.ReadAllText(FileName($"directory-{attempt}")).Trim();

        public void Reply(int attempt, string output, int exitCode = 0)
        {
            File.WriteAllText(FileName($"reply-{attempt}"), output);
            File.WriteAllText(FileName($"exit-{attempt}"), exitCode.ToString());
        }

        public async Task RunAsync(TurnRequest request, CancellationToken token)
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            var executable = FileName("isolated cli");
            await File.WriteAllTextAsync(executable, """
                #!/bin/sh
                set -eu
                [ "$PATH" = "/usr/bin:/bin" ]
                [ "$CODEX_HOME" = "$HOME/account" ]
                [ "$HTTPS_PROXY" = "http://127.0.0.1:1234" ]
                if env | grep -qE 'PRIVATE_FIXTURE|^CODEX_BINARY=' ; then exit 90; fi
                i=1
                while [ -e "$HOME/directory-$i" ]; do i=$((i+1)); done
                pwd > "$HOME/directory-$i"
                printf '%s\n' "$@" > "$HOME/args-$i"
                while [ "$#" -gt 0 ]; do
                  case "$1" in
                    --output-schema) shift; grep -q additionalProperties "$1" ;;
                    --image) shift; cat "$1" > "$HOME/image-$i" ;;
                  esac
                  shift
                done
                echo 'PRIVATE_FIXTURE context_length_exceeded' >&2
                """ + "\n" + BeforeInput + "\n" + """
                cat > "$HOME/prompt-$i"
                cat "$HOME/reply-$i"
                exit "$(cat "$HOME/exit-$i")"
                """, token);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            string? Variable(string key) => key switch
            {
                "CODEX_BINARY" => Executable ?? executable,
                "HOME" or "TMPDIR" => _root.FullName,
                "CODEX_HOME" => FileName("account"),
                "PATH" => "/usr/bin:/bin",
                "HTTPS_PROXY" => "http://127.0.0.1:1234",
                "HTTP_PROXY" => "http://user:PRIVATE_FIXTURE@invalid.invalid:1234",
                "QWENPAW_API_TOKEN" or "QWENPAW_OAUTH_KEY" or "OPENAI_API_KEY" or "CUSTOM_AGENT_SECRET"
                    or "CODEX_MCP_TOKEN" or "CODEX_APP_SERVER_URL" or "CODEX_THREAD_ID" or "NODE_OPTIONS" => Secret,
                _ => null
            };
            var loop = new CodexLoop(Variable);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token, token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await foreach (var item in loop.RunAsync(request, Execute, timeout.Token))
            {
                Events.Add(item);
                if (item.Message != null)
                {
                    Messages.Add(item.Message);
                    OnMessage?.Invoke();
                }
            }
        }

        private Task<ChatMessage> Execute(ToolCall call, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.NotEmpty(Messages);
            Assert.Equal(call, Assert.Single(Messages[^1].ToolCalls!));
            Calls++;
            OnExecute?.Invoke();
            return Task.FromResult(new ChatMessage(Role.User, "receipt", [call], "wrong", "wrong"));
        }

        public void Dispose()
        {
            try
            {
                foreach (var path in Directory.GetFiles(_root.FullName, "directory-*"))
                    Assert.False(Directory.Exists(File.ReadAllText(path).Trim()));
            }
            finally
            {
                _root.Delete(recursive: true);
            }
        }
    }
}
