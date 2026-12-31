using System.Diagnostics;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace.Tests;

public sealed class SearchAndShellTests : WorkspaceFixture
{
    public static bool Unix => !OperatingSystem.IsWindows();

    [Fact]
    public async Task SearchReturnsContextOnlyOnceAndSkipsGeneratedOrBinaryData()
    {
        await Workspace.WriteTextAsync("docs/guides/overview.md", "Intro\nPhase 1\nPhase 2\nOutro", Ct);
        await Workspace.WriteTextAsync("docs/other.csv", "Phase 3", Ct);
        await Workspace.WriteTextAsync("node_modules/a.md", "Phase 4", Ct);
        await Workspace.WriteBytesAsync("docs/raw.png", "Phase 5"u8.ToArray(), Ct);
        var response = await Tool("grep_search", new
        {
            pattern = "phase [12]", case_sensitive = false, is_regex = true, context_lines = 1, include_pattern = "*.md"
        });
        Assert.False(response.IsError, response.Text);
        Assert.Equal(["docs/guides/overview.md:1: Intro", "docs/guides/overview.md:2: Phase 1",
            "docs/guides/overview.md:3: Phase 2", "docs/guides/overview.md:4: Outro"],
            response.Text.Split(Environment.NewLine));
        var plain = await Workspace.SearchAsync("Phase 2|Phase 3|Phase 4|Phase 5", cancellationToken: Ct);
        Assert.Contains("Phase 2", plain);
        Assert.Contains("Phase 3", plain);
        Assert.DoesNotContain("Phase 4", plain);
        Assert.DoesNotContain("Phase 5", plain);
        Assert.True((await Tool("grep_search", new { pattern = "(", is_regex = true })).IsError);
        Assert.Contains("3: Phase 2", await Workspace.SearchAsync("Phase 2", "docs/guides/overview.md",
            showFile: false, cancellationToken: Ct));
    }

    [Fact]
    public async Task RecursiveGlobIsRelativeToTheChosenFolder()
    {
        await Workspace.WriteTextAsync("docs/q1.md", "one", Ct);
        await Workspace.WriteTextAsync("docs/sub/q2.md", "two", Ct);
        await Workspace.WriteTextAsync("outside/q3.md", "three", Ct);
        await Workspace.WriteTextAsync("docs/sub/q40.md", "forty", Ct);
        Assert.Equal(["docs/q1.md", "docs/sub/q2.md"], Workspace.Glob("**/q?.md", "docs", Ct));
        var response = await Tool("glob_search", new { path = "docs", pattern = "**/*.md" });
        Assert.False(response.IsError, response.Text);
        Assert.DoesNotContain("outside", response.Text);
        Assert.Contains("docs/sub/q40.md", response.Text);
    }

    [Fact]
    public async Task OversizedResponsesOfferContinuationAndRespectOutputCaps()
    {
        await Workspace.WriteTextAsync("lots.md", string.Join('\n', Enumerable.Repeat(new string('a', 100), 2000)), Ct);
        var file = await Tool("read_file", new { file_path = "lots.md" });
        Assert.Contains("Continue with start_line=", file.Text);
        Assert.InRange(file.Text.Length, 45_000, 50_000);
        var grep = await Tool("grep_search", new { pattern = "aaa" });
        Assert.Contains("Match limit", grep.Text);
        Assert.InRange(grep.Text.Length, 1, 50_000);
        await Workspace.WriteTextAsync("giant.md", new string('b', 60_000), Ct);
        var giant = await Tool("read_file", new { file_path = "giant.md" });
        Assert.Contains("truncated", giant.Text);
        Assert.InRange(giant.Text.Length, 1, 50_000);
    }

    [Fact]
    public async Task CurrentTimeUsesTheRequestedTimeZoneAndRefusesUnknownZones()
    {
        var clock = await Tool("get_current_time", new { timezone_name = "UTC" });
        Assert.False(clock.IsError, clock.Text);
        Assert.EndsWith("+00:00 (UTC)", clock.Text);
        var unknown = await Tool("get_current_time", new { timezone_name = "not-a-zone" });
        Assert.True(unknown.IsError);
    }

    [Fact(Skip = "Uses POSIX shell commands.", SkipUnless = nameof(Unix))]
    public async Task ShellStartsInSelectedFolderWithMinimalEnvironmentAndCapturesExitCode()
    {
        Workspace.CreateDirectory("docs");
        await Workspace.WriteTextAsync("docs/cwd.md", "working folder", Ct);
        var workspace = new WorkspaceService(Workspace.Root, allowShell: true);
        var call = Shell("cat cwd.md; echo $DOTNET_ROOT; echo diagnostic >&2; exit 7", cwd: "docs");
        var result = await workspace.ExecuteAsync(call, Ct);
        Assert.True(result.IsError);
        Assert.Contains("Exit code 7", result.Text);
        Assert.Contains("working folder", result.Text);
        Assert.Contains("diagnostic", result.Text);
        if (Environment.GetEnvironmentVariable("DOTNET_ROOT") is { Length: > 0 } dotnet)
            Assert.DoesNotContain(dotnet, result.Text);
        Assert.True((await workspace.ExecuteAsync(Shell("echo test", cwd: "../outside"), Ct)).IsError);
    }

    [Fact(Skip = "Uses POSIX shell commands.", SkipUnless = nameof(Unix))]
    public async Task ShellTimeoutAndCancellationDoNotWaitForCommandCompletion()
    {
        var workspace = new WorkspaceService(Workspace.Root, allowShell: true);
        var timer = Stopwatch.StartNew();
        var timeout = await workspace.ExecuteAsync(Shell("sleep 10", timeout: 0.1), Ct);
        Assert.True(timeout.IsError);
        Assert.Contains("timed out", timeout.Text);
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(5));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cts.CancelAfter(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workspace.ExecuteAsync(Shell("sleep 10"), cts.Token));
        Assert.True(timer.Elapsed < TimeSpan.FromSeconds(6));
    }

    [Fact(Skip = "Uses POSIX shell commands.", SkipUnless = nameof(Unix))]
    public async Task ShellDrainsBothPipesWithoutAnUnboundedTranscript()
    {
        var workspace = new WorkspaceService(Workspace.Root, allowShell: true);
        var result = await workspace.ExecuteAsync(Shell("yes A | head -c 100000; yes B | head -c 100000 >&2"), Ct);
        Assert.False(result.IsError, result.Text[..Math.Min(result.Text.Length, 100)]);
        Assert.Contains("Output truncated", result.Text);
        Assert.Contains("Standard error", result.Text);
        Assert.InRange(result.Text.Length, 1, 50_000);
    }

    private static ToolCall Shell(string command, string cwd = ".", double timeout = 30) =>
        new("command", "execute_shell_command", JsonSerializer.Serialize(new { command, cwd, timeout }));
}
