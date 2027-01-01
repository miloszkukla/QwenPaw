using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QwenPaw.Coding.Tests;

public sealed class EditorProcessTests : CodingFixture
{
    private const string ParentKey = "QWENPAW_TEST_EDITOR_SANDBOX";
    private const string TokenKey = "QWENPAW_TEST_EDITOR_TOKEN";

    [Fact]
    public async Task ExactlyOneProcessCanPublishTheSameSnapshot()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        var token = limit.Token;
        if (Environment.GetEnvironmentVariable(ParentKey) is { } parent)
        {
            Assert.StartsWith("paw-coding-", parent);
            Assert.All(parent, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-'));
            var expected = Guid.ParseExact(Environment.GetEnvironmentVariable(TokenKey)!, "N").ToString("N");
            var child = new GitProject(Path.Combine(Path.GetTempPath(), parent, new DirectoryInfo(Root).Name));
            var file = await child.OpenTextAsync("shared.md", token);
            Assert.Equal(expected, file.Text);
            await child.CreateTextAsync("ready.md", expected, token);
            while (!File.Exists(Path.Combine(child.Root, "start.md")))
                await Task.Delay(10, token);
            var outcome = await TrySaveAsync(child, file, "child", token);
            await child.CreateTextAsync("child.md", outcome, token);
            return;
        }

        string nonce = Guid.NewGuid().ToString("N");
        Write("shared.md", nonce);
        var original = await Project.OpenTextAsync("shared.md", token);
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new ProcessStartInfo(File.Exists(dotnet) ? dotnet : "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(EditorProcessTests).Assembly.Location);
        start.ArgumentList.Add($"--Tests:{typeof(EditorProcessTests).FullName}.{nameof(ExactlyOneProcessCanPublishTheSameSnapshot)}");
        start.Environment[ParentKey] = new DirectoryInfo(Root).Parent!.Name;
        start.Environment[TokenKey] = nonce;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot launch child test.");
        var stdout = process.StandardOutput.ReadToEndAsync(token);
        var stderr = process.StandardError.ReadToEndAsync(token);
        string ours;
        try
        {
            while (!File.Exists(FileAt("ready.md")) && !process.HasExited)
                await Task.Delay(10, token);
            if (process.HasExited)
                Assert.Fail(await stdout + await stderr);
            Assert.Equal(nonce, File.ReadAllText(FileAt("ready.md")));
            Write("start.md", "go");
            ours = await TrySaveAsync(Project, original, "parent", token);
            await process.WaitForExitAsync(token);
        }
        finally
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        Assert.True(process.ExitCode == 0, await stdout + await stderr);
        var theirs = File.ReadAllText(FileAt("child.md"));
        Assert.Equal(ours == "saved" ? "conflict" : "saved", theirs);
        Assert.Equal(ours == "saved" ? "parent" : "child", File.ReadAllText(FileAt("shared.md")));
        Assert.Empty(Directory.GetFiles(Root, ".qwenpaw-edit-*.tmp"));
    }

    private static async Task<string> TrySaveAsync(GitProject project, ProjectTextFile original, string text, CancellationToken token)
    {
        try
        {
            await project.SaveTextAsync(original, text, token);
            return "saved";
        }
        catch (ProjectFileConflictException)
        {
            return "conflict";
        }
    }
}
