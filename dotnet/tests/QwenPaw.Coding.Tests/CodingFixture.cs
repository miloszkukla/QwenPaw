using System.Diagnostics;

namespace QwenPaw.Coding.Tests;

public abstract class CodingFixture : IDisposable
{
    private readonly DirectoryInfo sandbox = Directory.CreateTempSubdirectory("paw-coding-");

    protected CodingFixture()
    {
        Root = Directory.CreateDirectory(Local("project [1] 工程")).FullName;
        Workspace = Directory.CreateDirectory(Local("workspace")).FullName;
        Project = new GitProject(Root);
    }

    protected string Workspace { get; }
    protected string Root { get; }
    protected GitProject Project { get; }
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    protected string Local(string filename) => Path.Combine(sandbox.FullName, filename);
    protected string FileAt(string path) => Path.Combine(Root, path);

    protected void Write(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileAt(path))!);
        File.WriteAllText(FileAt(path), value);
    }

    protected async Task<CommitInfo> InitialCommitAsync()
    {
        await Project.InitializeAsync(Ct);
        Write("notes.md", "First line.\n");
        await Project.StageAsync(["notes.md"], Ct);
        return await Project.CommitAsync("Initial notes", Ct);
    }

    // Fixture-only Git invocations create repository states absent from the desktop API.
    protected async Task GitAsync(params string[] args)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = Root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            info.Environment.Remove(key);
        info.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_ALLOW_PROTOCOL"] = "";
        foreach (string arg in args)
            info.ArgumentList.Add(arg);
        using var git = Process.Start(info)!;
        var error = git.StandardError.ReadToEndAsync(Ct);
        var output = git.StandardOutput.ReadToEndAsync(Ct);
        await git.WaitForExitAsync(Ct);
        string details = await error + await output;
        Assert.True(git.ExitCode == 0, details);
    }

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var file in sandbox.EnumerateFiles("*", SearchOption.AllDirectories))
                file.Attributes &= ~FileAttributes.ReadOnly;
        }
        sandbox.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
