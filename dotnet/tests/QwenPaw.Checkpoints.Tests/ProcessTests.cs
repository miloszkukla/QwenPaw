using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QwenPaw.Checkpoints.Tests;

public sealed class ProcessTests : CheckpointFixture
{
    private const string ActionKey = "QWENPAW_TEST_CHECKPOINT_CHILD";
    private const string RootKey = "QWENPAW_TEST_CHECKPOINT_FOLDER";
    private const string TokenKey = "QWENPAW_TEST_CHECKPOINT_TOKEN";

    [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
    private static extern int Duplicate(int fd);

    [Fact]
    public async Task ReleasingALeaseDoesNotDependOnAChildReachingExec()
    {
        if (!OperatingSystem.IsLinux()) return;
        // A fork can retain a duplicate of the open file description until exec closes it.
        // Hold one across the end of the snapshot to reproduce that window deterministically.
        Microsoft.Win32.SafeHandles.SafeFileHandle? inherited = null;
        var guard = new Guard(() =>
        {
            string path = Directory.EnumerateFiles(Storage, "active.lock", SearchOption.AllDirectories).Single();
            var fd = Directory.EnumerateFiles("/proc/self/fd").Single(p => new FileInfo(p).LinkTarget == path);
            inherited = new(Duplicate(int.Parse(Path.GetFileName(fd))), ownsHandle: true);
            Assert.False(inherited.IsInvalid);
            return Task.CompletedTask;
        });
        try
        {
            await Reopen(guard: guard).SnapshotAsync("holder");
            Assert.True(guard.Released);
            Assert.Single(await Service.ListAsync());
        }
        finally { inherited?.Dispose(); }
    }

    [Fact]
    public async Task CrossProcessAccess()
    {
        if (Environment.GetEnvironmentVariable(ActionKey) is { } action)
        {
            await RunChildActionAsync(action);
            return;
        }

        string path = Write("initial");
        await Service.SetOptionsAsync(new(true, DebounceSeconds: 0));
        await Service.SnapshotAsync("first");
        var stale = await Service.PreviewResetAsync();
        Write("new version");
        await InvokeChildAsync("capture");
        Assert.Equal(CheckpointKind.Automatic, (await Service.TimelineAsync())[0].Kind);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service.ResetAsync(stale.Token));

        var guard = new Guard(() => InvokeChildAsync("busy"));
        await Reopen(guard: guard).SnapshotAsync("under lock");
        Assert.True(guard.Released);
        Assert.Equal(3, (await Service.ListAsync()).Count);
        var plan = await Service.PreviewResetAsync();
        await InvokeChildAsync("reset", plan.Token);
        Assert.False((await Service.GetOptionsAsync()).Automatic);
        Assert.Empty(await Service.ListAsync());
        Assert.Equal("new version", File.ReadAllText(path));
    }

    private static async Task RunChildActionAsync(string action)
    {
        var name = Environment.GetEnvironmentVariable(RootKey)!;
        Assert.StartsWith("paw-history-", name);
        Assert.All(name, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-'));
        string root = Path.Combine(Path.GetTempPath(), name);
        var service = new WorkspaceCheckpoints(Path.Combine(root, "project"), Path.Combine(root, "storage"),
            action == "busy" ? "another-session" : "one");
        switch (action)
        {
            case "busy":
                await Assert.ThrowsAnyAsync<IOException>(() => service.SnapshotAsync("contender"));
                break;
            case "capture":
                Assert.True((await service.GetOptionsAsync()).Automatic);
                Assert.NotNull(await service.TryAutoSnapshotAsync("synthetic message"));
                break;
            case "reset":
                Assert.Equal(3, await service.ResetAsync(Environment.GetEnvironmentVariable(TokenKey)!));
                break;
            default:
                throw new InvalidOperationException("Unknown test operation.");
        }
        using var marker = new FileStream(Path.Combine(root, action + ".done"), FileMode.CreateNew);
        marker.WriteByte(1);
    }

    private async Task InvokeChildAsync(string action, string? token = null)
    {
        string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new ProcessStartInfo
        {
            FileName = File.Exists(dotnet) ? dotnet : "dotnet",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(ProcessTests).Assembly.Location);
        start.ArgumentList.Add($"--Tests:{typeof(ProcessTests).FullName}.{nameof(CrossProcessAccess)}");
        start.Environment[ActionKey] = action;
        start.Environment[RootKey] = Root.Name;
        if (token != null) start.Environment[TokenKey] = token;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch child test.");
        using var bound = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var stdout = child.StandardOutput.ReadToEndAsync(bound.Token);
        var stderr = child.StandardError.ReadToEndAsync(bound.Token);
        try { await child.WaitForExitAsync(bound.Token); }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        string output = await stdout + await stderr;
        Assert.True(child.ExitCode == 0, output);
        Assert.True(File.Exists(Path.Combine(Root.FullName, action + ".done")), output);
    }
}
