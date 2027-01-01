using System.Diagnostics;
using Xunit;

namespace QwenPaw.Harness.Tests;

public sealed class CodexLoginProcessTests : IDisposable
{
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(20));
    private CancellationToken Token => _deadline.Token;
    public void Dispose() => _deadline.Dispose();
    private static readonly TimeSpan Watchdog = TimeSpan.FromSeconds(8);

    [Fact]
    public async Task PreCancellationDoesNotReadTheEnvironmentOrStartAnything()
    {
        int calls = 0;
        var loop = new CodexLoop(_ => { calls++; throw new InvalidOperationException("PRIVATE_FIXTURE"); });
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        lifetime.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop.CheckLoginStatusAsync(lifetime.Token));
        Assert.Equal(lifetime.Token, error.CancellationToken);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task APrivateEnvironmentLookupFailureNeverEscapesAsADiagnostic()
    {
        var loop = new CodexLoop(_ => throw new IOException("PRIVATE_FIXTURE account@example.invalid"));
        Assert.Equal(CodexLoginStatus.Inconclusive, await loop.CheckLoginStatusAsync(Token));
    }

    [Fact]
    public async Task AMissingAbsoluteExecutableDoesNotFallBackToARealCli()
    {
        using var fixture = new Fixture();
        Assert.Equal(CodexLoginStatus.MissingCli, await fixture.Loop.CheckLoginStatusAsync(Token));
        Assert.False(File.Exists(fixture.Marker("attempts")));
    }

    [Fact]
    public async Task ExistingButNonExecutableFilesAreInconclusive()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Install("exit 0");
        File.SetUnixFileMode(fixture.Executable, UnixFileMode.UserRead);
        Assert.Equal(CodexLoginStatus.Inconclusive, await fixture.Loop.CheckLoginStatusAsync(Token));
        Assert.False(File.Exists(fixture.Marker("attempts")));
    }

    [Theory]
    [InlineData("echo 'Logged in using ChatGPT' >&2", CodexLoginStatus.ChatGpt)]
    [InlineData("printf 'Logged in using Chat'; printf 'GPT\\n'", CodexLoginStatus.ChatGpt)]
    [InlineData("echo 'Logged in using an API key - PRIVATE_FIXTURE' >&2", CodexLoginStatus.ApiKey)]
    [InlineData("echo 'API key configured - PRIVATE_FIXTURE' >&2\necho 'Authentication is checked when you send a request.' >&2",
        CodexLoginStatus.ApiKey)]
    [InlineData("echo 'Not logged in' >&2\nexit 1", CodexLoginStatus.SignedOut)]
    [InlineData("echo 'Not logged in' >&2\nexit 2", CodexLoginStatus.Inconclusive)]
    [InlineData("echo 'Logged in using ChatGPT'\nexit 1", CodexLoginStatus.Inconclusive)]
    [InlineData("echo 'Logged in using ChatGPT'\necho 'Not logged in' >&2", CodexLoginStatus.Inconclusive)]
    [InlineData("echo 'PRIVATE_FIXTURE account@example.invalid' >&2\nexit 1", CodexLoginStatus.Inconclusive)]
    [InlineData("printf '\\377Logged in using ChatGPT\\n'", CodexLoginStatus.Inconclusive)]
    [InlineData("exit 0", CodexLoginStatus.Inconclusive)]
    public async Task RunsOnlyLoginStatusWithNoInputAndAPrivateEmptyWorkingDirectory(string script, CodexLoginStatus expected)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Install(script);
        var status = await fixture.Loop.CheckLoginStatusAsync(Token);
        Assert.Equal(expected, status);
        Assert.DoesNotContain("PRIVATE_FIXTURE", status.ToString());
        fixture.AssertSingleCallAndCleanup();
    }

    [Fact]
    public async Task RepeatedRequestsUseDifferentDirectoriesAndNeverCacheAccountState()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Install("""
            if [ -e "$HOME/first" ]; then echo 'Not logged in' >&2; exit 1; fi
            : > "$HOME/first"
            echo 'Logged in using ChatGPT' >&2
            """);
        Assert.Equal(CodexLoginStatus.ChatGpt, await fixture.Loop.CheckLoginStatusAsync(Token));
        Assert.Equal(CodexLoginStatus.SignedOut, await fixture.Loop.CheckLoginStatusAsync(Token));
        var directories = await File.ReadAllLinesAsync(fixture.Marker("attempts"), Token);
        Assert.Equal(2, directories.Length);
        Assert.NotEqual(directories[0], directories[1]);
        Assert.All(directories, path => Assert.False(Directory.Exists(path)));
    }

    [Theory]
    [InlineData("printf 'Logged in using ChatGPT%4097s' ''")]
    [InlineData("printf 'Logged in using ChatGPT%4097s' '' >&2")]
    [InlineData("printf '%4097s' ''\necho 'Logged in using ChatGPT' >&2")]
    [InlineData("printf '%4097s' '' >&2\necho 'Logged in using ChatGPT'")]
    public async Task EitherPipeOverflowStopsAHangingProcessBeforeTheDeadline(string script)
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Install(script + "\nexec sleep 60");
        var status = await fixture.Loop.CheckLoginStatusAsync(Token).WaitAsync(Watchdog, Token);
        Assert.Equal(CodexLoginStatus.Inconclusive, status);
        fixture.AssertSingleCallAndCleanup();
    }

    [Fact]
    public async Task DeadlineStopsAHungProcessDespiteAPlausibleEarlyAnswer()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Install("echo 'Logged in using ChatGPT' >&2\nexec sleep 60");
        var status = await fixture.Loop.CheckLoginStatusAsync(TimeSpan.FromSeconds(1), Token).WaitAsync(Watchdog, Token);
        Assert.Equal(CodexLoginStatus.Inconclusive, status);
        fixture.AssertSingleCallAndCleanup();
    }

    [Fact]
    public async Task CallerCancellationKillsTheWaitingProcessAndDoesNotConvertToAStatus()
    {
        if (OperatingSystem.IsWindows()) return;
        using var fixture = new Fixture();
        fixture.Install("echo 'Logged in using an API key - PRIVATE_FIXTURE' >&2\n: > \"$HOME/ready\"\nexec sleep 60");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var pending = fixture.Loop.CheckLoginStatusAsync(lifetime.Token);
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(Token);
        guard.CancelAfter(Watchdog);
        while (!File.Exists(fixture.Marker("ready"))) await Task.Delay(10, guard.Token);
        lifetime.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Watchdog, Token));
        Assert.Equal(lifetime.Token, error.CancellationToken);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain("PRIVATE_FIXTURE", error.Message);
        fixture.AssertSingleCallAndCleanup();
    }

    private sealed class Fixture : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw fake login ");
        public string Marker(string name) => Path.Combine(_root.FullName, name);
        public string Executable => Marker("codex fixture;no-shell");
        public CodexLoop Loop { get; }

        public Fixture()
        {
            Directory.CreateDirectory(Marker("account"));
            Loop = new CodexLoop(name => name switch
            {
                "CODEX_BINARY" => Executable,
                "HOME" or "TMPDIR" => _root.FullName,
                "CODEX_HOME" => Marker("account"),
                "PATH" => "/usr/bin:/bin",
                "HTTPS_PROXY" => "http://127.0.0.1:1234",
                "HTTP_PROXY" => "http://user:PRIVATE_FIXTURE@invalid.invalid:1234",
                "QWENPAW_API_TOKEN" or "OPENAI_API_KEY" or "CODEX_API_KEY" or "CODEX_MCP_TOKEN" or "CODEX_APP_SERVER_URL"
                    or "CODEX_THREAD_ID" or "NODE_OPTIONS" or "LD_PRELOAD" => "PRIVATE_FIXTURE",
                _ => null
            });
        }

        public void Install(string script)
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            File.WriteAllText(Executable, """
                #!/bin/sh
                set -eu
                pwd >> "$HOME/attempts"
                printf '%s\n' "$$" > "$HOME/pid"
                printf '%s\n' "$@" > "$HOME/args"
                [ "$#" -eq 2 ] && [ "$1" = login ] && [ "$2" = status ] || exit 91
                [ "$CODEX_HOME" = "$HOME/account" ]
                [ "$PATH" = /usr/bin:/bin ]
                [ "$HTTPS_PROXY" = http://127.0.0.1:1234 ]
                if env | grep -qE 'PRIVATE_FIXTURE|^CODEX_BINARY='; then exit 92; fi
                [ "$PWD" != "$HOME" ] && [ "$PWD" != "$CODEX_HOME" ] || exit 93
                [ -z "$(ls -A)" ]
                ls -ld . | grep -q '^drwx------'
                if IFS= read -r line; then exit 94; fi
                : > scratch
                : > "$HOME/checked"
                """ + "\n" + script + "\n");
            File.SetUnixFileMode(Executable, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        public void AssertSingleCallAndCleanup()
        {
            Assert.True(File.Exists(Marker("checked")));
            Assert.Equal(new[] { "login", "status" }, File.ReadAllLines(Marker("args")));
            string directory = Assert.Single(File.ReadAllLines(Marker("attempts")));
            Assert.StartsWith("qwenpaw-codex-status-", Path.GetFileName(directory));
            Assert.False(Directory.Exists(directory));
            int id = int.Parse(File.ReadAllText(Marker("pid")));
            try
            {
                using var process = Process.GetProcessById(id);
                Assert.True(process.HasExited);
            }
            catch (ArgumentException) { }
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
