using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QwenPaw.Variables.Tests;

public sealed class VariableProcessTests : VariableFixture
{
    private const string ChildAction = "QWENPAW_TEST_VARIABLES_CHILD";
    private const string ParentRoot = "QWENPAW_TEST_VARIABLES_ROOT";

    [Fact]
    public async Task ApplicationProcessesHonorLocksAndStaleRevisions()
    {
        if (Environment.GetEnvironmentVariable(ChildAction) is { } operation)
        {
            await RunInChildAsync(operation);
            return;
        }

        var initial = await Store.SetAsync(Name, Value, expectedRevision: 0, cancellationToken: Ct);
        string lockFile = Assert.Single(Directory.GetFiles(Folder, "*.lock"));
        using (var held = new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            await InvokeAsync("blocked");
        Assert.Equal(Value, await Store.ReadAsync(Name, Ct));
        await InvokeAsync("write");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store.DeleteAsync(Name, initial.Revision, Ct));
        Assert.Equal("child update", await Store.ReadAsync(Name, Ct));
        Assert.Equal(2, (await Store.ListAsync(Ct)).Revision);
    }

    private static async Task RunInChildAsync(string operation)
    {
        string name = Environment.GetEnvironmentVariable(ParentRoot)!;
        Assert.StartsWith("paw-variables-", name);
        Assert.All(name, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-'));
        string root = Path.Combine(Path.GetTempPath(), name);
        string directory = Path.Combine(root, "private");
        Assert.True(Directory.Exists(directory));
        using var store = new VariableStore(directory, Agent, Key);
        switch (operation)
        {
            case "blocked":
                using (var bound = new CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
                {
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        store.SetAsync(Name, "blocked", expectedRevision: 1, cancellationToken: bound.Token));
                }
                break;
            case "write":
                Assert.Equal(Value, await store.ReadAsync(Name, Ct));
                await store.SetAsync(Name, "child update", expectedRevision: 1, cancellationToken: Ct);
                break;
            default:
                throw new InvalidOperationException("Unknown test operation.");
        }
        using var signal = new FileStream(Path.Combine(root, operation + ".done"), FileMode.CreateNew);
        signal.WriteByte(1);
    }

    private async Task InvokeAsync(string operation)
    {
        string runtime = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", ".."));
        var start = new ProcessStartInfo(Path.Combine(runtime, OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Root.FullName,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(typeof(VariableProcessTests).Assembly.Location);
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(VariableProcessTests).FullName}.{nameof(ApplicationProcessesHonorLocksAndStaleRevisions)}");
        start.Environment.Clear();
        start.Environment[ChildAction] = operation;
        start.Environment[ParentRoot] = Root.Name;
        start.Environment["DOTNET_ROOT"] = runtime;
        start.Environment["HOME"] = Root.FullName;
        start.Environment["TMPDIR"] = Path.GetTempPath();
        start.Environment["TEMP"] = Path.GetTempPath();
        if (OperatingSystem.IsWindows())
            start.Environment["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        using var child = Process.Start(start)!;
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        bound.CancelAfter(TimeSpan.FromSeconds(45));
        var stdout = child.StandardOutput.ReadToEndAsync(bound.Token);
        var stderr = child.StandardError.ReadToEndAsync(bound.Token);
        try { await child.WaitForExitAsync(bound.Token); }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        string output = await stdout + await stderr;
        Assert.True(child.ExitCode == 0, output);
        Assert.True(File.Exists(Path.Combine(Root.FullName, operation + ".done")), output);
    }
}
