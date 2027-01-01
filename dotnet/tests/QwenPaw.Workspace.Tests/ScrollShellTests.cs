using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Variables;

namespace QwenPaw.Workspace.Tests;

public sealed class ScrollShellTests : WorkspaceFixture
{
    private const int Limit = 1_000_000;
    private const string Header = "Exit code 0\n";
    private const string Marker = "\n[Output truncated.]";
    private const string Separator = "\nStandard error\n";
    public static bool Unix => !OperatingSystem.IsWindows();
    private WorkspaceService ShellHost() => new(Workspace.Root, allowShell: true);
    private static string Show(string file) => (Unix ? "cat " : "type ") + file;
    private static string Both => Unix ? "cat out.md; cat err.md >&2" : "type out.md & type err.md 1>&2";
    private static ToolCall Command(string command, double timeout = 20) =>
        new("approved", "execute_shell_command", JsonSerializer.Serialize(new { command, timeout }));

    [Theory]
    [InlineData(0)]
    [InlineData(55_000)]
    [InlineData(999_988)]
    [InlineData(999_989)]
    [InlineData(1_500_000)]
    public async Task SingleStreamUsesAvailableBudgetIncludingExitHeaderAndMarker(int size)
    {
        string payload = new('q', size);
        await Workspace.WriteTextAsync("out.md", payload, Ct);
        var host = ShellHost();
        var call = Command(Show("out.md"));
        Assert.Equal(WorkspaceGuardDecision.RequireApproval, host.InspectTool(call).Decision);
        var result = await host.ExecuteForScrollAsync(call, Ct);
        Assert.False(result.IsError);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.Equal(call.Name, result.ToolName);
        if (payload.Length + Header.Length <= Limit) Assert.Equal(Header + payload, result.Text);
        else
        {
            Assert.Equal(Limit, result.Text.Length);
            Assert.Equal(Header + payload[..(Limit - Header.Length - Marker.Length)] + Marker, result.Text);
        }
        var normal = await host.ExecuteAsync(call, Ct);
        Assert.InRange(normal.Text.Length, 0, 50_000);
        if (size > 50_000) Assert.EndsWith(Marker, normal.Text);
        Assert.Equal("out.md", Assert.Single(Workspace.ListFiles()).Path);
    }

    [Fact]
    public async Task BothPipesDrainToCompletionAndRetainSeparateTruncationMarkers()
    {
        await Workspace.WriteTextAsync("out.md", new string('A', 1_300_000), Ct);
        await Workspace.WriteTextAsync("err.md", new string('B', 1_300_000), Ct);
        var command = Both + (Unix ? "; exit 7" : " & exit /b 7");
        var result = await ShellHost().ExecuteForScrollAsync(Command(command), Ct);
        Assert.True(result.IsError);
        Assert.StartsWith("Exit code 7\n", result.Text);
        Assert.Equal(Limit, result.Text.Length);
        var streams = result.Text.Split(Separator);
        Assert.Equal(2, streams.Length);
        Assert.EndsWith(Marker, streams[0]);
        Assert.EndsWith(Marker, streams[1]);
        Assert.InRange(streams[0].Count(c => c == 'A'), 490_000, 500_000);
        Assert.InRange(streams[1].Count(c => c == 'B'), 490_000, 500_000);
        Assert.Equal(2, Workspace.ListFiles().Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SmallDiagnosticsDoNotLoseSpaceToAnOversizedOtherPipe(bool largeOutput)
    {
        const string shortText = "useful diagnostic";
        string huge = new('x', Limit + 200);
        await Workspace.WriteTextAsync("out.md", largeOutput ? huge : shortText, Ct);
        await Workspace.WriteTextAsync("err.md", largeOutput ? shortText : huge, Ct);
        var result = await ShellHost().ExecuteForScrollAsync(Command(Both), Ct);
        Assert.False(result.IsError);
        Assert.Equal(Limit, result.Text.Length);
        var streams = result.Text[Header.Length..].Split(Separator);
        Assert.Equal(2, streams.Length);
        Assert.Equal(shortText, streams[largeOutput ? 1 : 0]);
        string clipped = streams[largeOutput ? 0 : 1];
        Assert.EndsWith(Marker, clipped);
        Assert.True(clipped.Length > 990_000);
    }

    [Theory]
    [InlineData(false, 33_787)]
    [InlineData(true, 690_000)]
    [InlineData(false, 999_995)]
    [InlineData(true, 1_049_595)]
    [InlineData(false, 1_500_000)]
    public async Task CredentialInEitherPipeWithholdsEverythingIncludingTheOtherPipe(bool inOutput, int padding)
    {
        string fixture = new string('x', padding) + "\napi_key=synthetic-fixture-only\n" + new string('y', 120_000);
        string clean = "other-pipe-header" + new string('z', 750_000);
        await File.WriteAllTextAsync(Local("out.md"), inOutput ? fixture : clean, Ct);
        await File.WriteAllTextAsync(Local("err.md"), inOutput ? clean : fixture, Ct);
        var result = await ShellHost().ExecuteForScrollAsync(Command(Both), Ct);
        Assert.True(result.IsError);
        Assert.Equal("Command output appears to contain credentials and was withheld.", result.Text);
        Assert.DoesNotContain("synthetic-fixture-only", result.Text);
        Assert.DoesNotContain("other-pipe-header", result.Text);
    }

    [Fact]
    public async Task TheLegacyCredentialReviewAlsoRunsOnTheFinalCombinedResponse()
    {
        await File.WriteAllTextAsync(Local("out.md"), "token=", Ct);
        await File.WriteAllTextAsync(Local("err.md"), "synthetic-diagnostic", Ct);
        var host = ShellHost();
        var normal = await host.ExecuteAsync(Command(Both), Ct);
        Assert.True(normal.IsError);
        Assert.Contains("withheld", normal.Text);
        var result = await host.ExecuteForScrollAsync(Command(Both), Ct);
        Assert.True(result.IsError);
        Assert.Equal(normal.Text, result.Text);
    }

    [Fact(Skip = "Uses UTF-8 POSIX command output.", SkipUnless = nameof(Unix))]
    public async Task ShellHasWholeUnicodeElementsAtTheLimitAndAcrossPipeReads()
    {
        string prefix = "数据🌏" + new string('x', Limit - Header.Length - Marker.Length - "数据🌏".Length - 3);
        string content = prefix + "👩‍🚀" + new string('z', 100);
        await Workspace.WriteTextAsync("out.md", content, Ct);
        var result = await ShellHost().ExecuteForScrollAsync(Command(Show("out.md")), Ct);
        Assert.Equal(Header + prefix + Marker, result.Text);
        Assert.True(new UTF8Encoding(false, true).GetByteCount(result.Text) > 0);
    }

    [Fact(Skip = "Uses POSIX environment syntax.", SkipUnless = nameof(Unix))]
    public async Task PrivateVariablesRemainOnTheSmallRedactedPathAndNeverEnterScroll()
    {
        byte[] key = Enumerable.Range(1, 32).Select(n => (byte)n).ToArray();
        using var settings = new VariableStore(Path.Combine(Outside, "fixture"), "agent", key);
        await settings.SetAsync("DEMO_LABEL", "synthetic-value", allowShell: true, cancellationToken: Ct);
        using var variables = await settings.ShellAsync(Ct);
        string text = new('q', 72_000);
        await Workspace.WriteTextAsync("out.md", text, Ct);
        var host = ShellHost();
        var call = Command("printf '%s' \"$DEMO_LABEL\"; cat out.md");
        var original = await host.ExecuteWithVariablesAsync(call, variables, Ct);
        Assert.False(original.IsError);
        Assert.Equal(Header + "[redacted]", original.Text);
        var archived = await host.ExecuteForScrollAsync(call, Ct);
        Assert.Equal(Header + text, archived.Text);
        Assert.DoesNotContain("synthetic-value", archived.Text);
    }

    [Fact]
    public async Task ApprovalAndWorkspacePolicyRemainEffectiveForTheOptInPath()
    {
        var call = Command("echo synthetic");
        Assert.True((await Workspace.ExecuteForScrollAsync(call, Ct)).IsError);
        var protectedHost = new WorkspaceService(Workspace.Root, true, new(ProtectedPaths: ["payroll/"]));
        Assert.True((await protectedHost.ExecuteForScrollAsync(call, Ct)).IsError);
        var denied = new WorkspaceService(Workspace.Root, true, new(DenyRules:
            [new WorkspaceToolRule("RULE", "execute_shell_command", "command", "synthetic")]));
        Assert.True((await denied.ExecuteForScrollAsync(call, Ct)).IsError);
        Assert.Equal((await denied.ExecuteAsync(call, Ct)).Text, (await denied.ExecuteForScrollAsync(call, Ct)).Text);
        var unsafePath = Command("cat .env");
        var host = ShellHost();
        Assert.Equal(WorkspaceGuardDecision.Deny, host.InspectTool(unsafePath).Decision);
        Assert.True((await host.ExecuteForScrollAsync(unsafePath, Ct)).IsError);
        using var stopped = new CancellationTokenSource();
        await stopped.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.ExecuteForScrollAsync(Command("echo synthetic > unexpected.md"), stopped.Token));
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task RequiredIsolationStillUsesTheReviewedWorkspaceSnapshot()
    {
        var host = new WorkspaceService(Workspace.Root, true, new(Isolation: WorkspaceIsolation.Required));
        var status = await WorkspaceService.CheckIsolationAsync(Ct);
        string content = new('s', 75_000);
        await Workspace.WriteTextAsync("out.md", content, Ct);
        var result = await host.ExecuteForScrollAsync(Command(Show("out.md")), Ct);
        if (status.Available) Assert.Equal(Header + content, result.Text);
        else Assert.True(result.IsError);
    }

    [Fact(Skip = "Uses POSIX shell commands.", SkipUnless = nameof(Unix))]
    public async Task TimeoutAndCallerCancellationInterruptBufferedPipeReads()
    {
        await Workspace.WriteTextAsync("out.md", new string('x', Limit + 100_000), Ct);
        var host = ShellHost();
        const string command = "cat out.md; printf buffered >&2; sleep 10";
        var timeout = await host.ExecuteForScrollAsync(Command(command, .3), Ct)
            .WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(timeout.IsError);
        Assert.Contains("timed out", timeout.Text);
        Assert.DoesNotContain("buffered", timeout.Text);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            host.ExecuteForScrollAsync(Command(command), stop.Token).WaitAsync(TimeSpan.FromSeconds(5), Ct));
    }
}
