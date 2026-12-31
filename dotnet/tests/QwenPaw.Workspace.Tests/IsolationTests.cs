using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace.Tests;

public sealed class IsolationTests : WorkspaceFixture
{
    private WorkspaceService Isolated() => new(Workspace.Root, true,
        new(Isolation: WorkspaceIsolation.Required, ProtectedPaths: ["finance/", "**/*.restricted"]));

    private static ToolCall Shell(string command, string cwd = ".", double timeout = 20) =>
        new("isolated", "execute_shell_command", JsonSerializer.Serialize(new { command, cwd, timeout }));

    [Fact]
    public async Task RequiredIsolationNeverFallsBackToAnUnconfinedProcess()
    {
        var host = Isolated();
        var status = await WorkspaceService.CheckIsolationAsync(Ct);
        var shell = Assert.Single(host.Tools, tool => tool.Name == "execute_shell_command");
        Assert.True(shell.RequiresApproval);
        Assert.Contains("read-only", shell.Description);
        var result = await host.ExecuteAsync(Shell("echo attempted > marker.md"), Ct);
        Assert.True(result.IsError, result.Text);
        Assert.False(File.Exists(Local("marker.md")));
        if (!status.Available)
            Assert.True((await host.ExecuteAsync(Shell("echo should-never-run"), Ct)).IsError);
    }

    [Fact]
    public async Task SnapshotOnlyIncludesPermittedWorkspaceContent()
    {
        var status = await WorkspaceService.CheckIsolationAsync(Ct);
        Assert.SkipUnless(status.Available, status.Detail);
        await Workspace.WriteTextAsync("docs/ok.md", "visible-document", Ct);
        await Workspace.WriteTextAsync("finance/hidden.md", "protected-marker", Ct);
        await Workspace.WriteTextAsync("payroll.restricted", "protected-marker", Ct);
        await File.WriteAllTextAsync(Local("embedded.md"), "-----BEGIN PRIVATE KEY-----\nsynthetic\n-----END PRIVATE KEY-----", Ct);
        await File.WriteAllTextAsync(Local(".env"), "synthetic", Ct);
        await File.WriteAllTextAsync(Path.Combine(Outside, "outside.md"), "outside", Ct);
        File.CreateSymbolicLink(Local("link.md"), Path.Combine(Outside, "outside.md"));
        var result = await Isolated().ExecuteAsync(Shell("pwd; cat ok.md; ls -a /workspace", "docs"), Ct);
        Assert.False(result.IsError, result.Text);
        Assert.Contains("/workspace/docs", result.Text);
        Assert.Contains("visible-document", result.Text);
        Assert.DoesNotContain("finance", result.Text);
        Assert.DoesNotContain("payroll", result.Text);
        Assert.DoesNotContain("embedded", result.Text);
        Assert.DoesNotContain(".env", result.Text);
        Assert.DoesNotContain("link.md", result.Text);
        Assert.DoesNotContain(Workspace.Root, result.Text);
    }

    [Fact]
    public async Task SandboxHasItsOwnNetworkAndScratchAndCannotReadHostSibling()
    {
        var status = await WorkspaceService.CheckIsolationAsync(Ct);
        Assert.SkipUnless(status.Available, status.Detail);
        var service = Isolated();
        var sibling = Path.Combine(Outside, "outside.md");
        await File.WriteAllTextAsync(sibling, "outside", Ct);
        var probe = await service.ExecuteAsync(Shell($"test ! -e '{sibling}' && readlink /proc/self/ns/net"), Ct);
        Assert.False(probe.IsError, probe.Text);
        Assert.Contains("net:[", probe.Text);
        Assert.DoesNotContain(new FileInfo("/proc/self/ns/net").LinkTarget!, probe.Text);
        var scratch = await service.ExecuteAsync(Shell("printf scratch > /tmp/ephemeral && cat /tmp/ephemeral"), Ct);
        Assert.False(scratch.IsError, scratch.Text);
        Assert.Contains("scratch", scratch.Text);
        var next = await service.ExecuteAsync(Shell("test ! -e /tmp/ephemeral && echo empty"), Ct);
        Assert.False(next.IsError, next.Text);
        Assert.Contains("empty", next.Text);
    }

    [Fact]
    public async Task SnapshotSizeFailureDoesNotRunTheHostCommand()
    {
        string file = Local("oversize.bin");
        using (var stream = File.Create(file))
            stream.SetLength(WorkspaceService.MaxFileBytes + 1L);
        var result = await Isolated().ExecuteAsync(Shell("echo attempted > marker.md"), Ct);
        Assert.True(result.IsError);
        Assert.False(File.Exists(Local("marker.md")));
    }

    [Fact]
    public async Task IsolatedTimeoutAndCallerCancellationAreDistinct()
    {
        var status = await WorkspaceService.CheckIsolationAsync(Ct);
        Assert.SkipUnless(status.Available, status.Detail);
        var service = Isolated();
        var timedOut = await service.ExecuteAsync(Shell("sleep 10", timeout: .2), Ct);
        Assert.True(timedOut.IsError);
        Assert.Contains("timed out", timedOut.Text);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        cancel.CancelAfter(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExecuteAsync(Shell("sleep 10"), cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkspaceService.CheckIsolationAsync(cancel.Token));
    }

    [Fact]
    public async Task HostShellOutputWithCredentialMarkersIsWithheld()
    {
        await File.WriteAllTextAsync(Local("sample.md"), "-----BEGIN PRIVATE KEY-----\nsynthetic\n-----END PRIVATE KEY-----", Ct);
        var service = new WorkspaceService(Workspace.Root, allowShell: true);
        var result = await service.ExecuteAsync(Shell(OperatingSystem.IsWindows() ? "type sample.md" : "cat sample.md"), Ct);
        Assert.True(result.IsError);
        Assert.Contains("withheld", result.Text);
        Assert.DoesNotContain("synthetic", result.Text);
    }
}
