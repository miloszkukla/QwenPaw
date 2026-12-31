using System.Diagnostics;

namespace QwenPaw.Workspace.Tests;

public sealed class BoundaryTests : WorkspaceFixture
{
    public static bool Unix => !OperatingSystem.IsWindows();
    public static bool Linux => OperatingSystem.IsLinux();

    [Theory]
    [InlineData("../outside/file.md")]
    [InlineData("docs/../../outside/file.md")]
    [InlineData(@"..\outside\file.md")]
    [InlineData("//server/share/file.md")]
    [InlineData(@"\Windows\file.md")]
    [InlineData(@"D:\project\file.md")]
    [InlineData("C:side.md")]
    [InlineData("notes.md:side")]
    [InlineData("docs/CON.md")]
    [InlineData("COM1.exe")]
    [InlineData("docs/.. /file.md")]
    [InlineData(".env")]
    [InlineData("docs/.env.local")]
    [InlineData("docs/.qwenpaw.secret/token")]
    [InlineData("docs/.git/config")]
    [InlineData("nested/SecretS.json")]
    [InlineData("providers.json")]
    [InlineData("channels.json")]
    [InlineData("skill.json")]
    [InlineData("skills/unreviewed/SKILL.md")]
    [InlineData("envs.json")]
    [InlineData("aws/credentials")]
    [InlineData("id_rsa")]
    [InlineData("archive/private.pem")]
    [InlineData("qwenpaw.sqlite3-wal")]
    [InlineData("docs/project.db-shm")]
    [InlineData("nested/app.api_key.json")]
    public async Task DeniedPathsAreRejectedBeforeSideEffects(string path)
    {
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.WriteTextAsync(path, "value", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.ReadBytesAsync(path, Ct));
        var read = await Tool("read_file", new { file_path = path });
        Assert.True(read.IsError);
        Assert.DoesNotContain(Workspace.Root, read.Text);
        Assert.Empty(Directory.GetFileSystemEntries(Workspace.Root));
        Assert.Empty(Directory.GetFileSystemEntries(Outside));
    }

    [Fact]
    public async Task CredentialsAndAppStateAreExcludedFromSearchReadAndContext()
    {
        const string sentinel = "should-never-be-shown";
        await File.WriteAllTextAsync(Local(".env"), sentinel, Ct);
        await File.WriteAllTextAsync(Local("credentials.json"), sentinel, Ct);
        await File.WriteAllTextAsync(Local("providers.json"), sentinel, Ct);
        await File.WriteAllTextAsync(Local("state.sqlite3"), sentinel, Ct);
        await File.WriteAllTextAsync(Local("MEMORY.md"), $"api_key = {sentinel}", Ct);
        await File.WriteAllTextAsync(Local("terms.md"), $"Authorization: Bearer {sentinel}", Ct);
        await File.WriteAllTextAsync(Local("todo.md"), "visible", Ct);
        await File.WriteAllTextAsync(Local("setup.md"), new string(' ', 65530) + "SERVICE_API_KEY=" + sentinel, Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.ReadBytesAsync("setup.md", Ct));
        Assert.True(WorkspaceService.ContainsCredentials("SERVICE_ACCESS_TOKEN=" + sentinel));
        Assert.True(WorkspaceService.ContainsCredentials("sk-" + new string('x', 24)));
        Assert.DoesNotContain(Workspace.Glob("**/*", cancellationToken: Ct), p => p is ".env" or "credentials.json" or "providers.json" or "state.sqlite3");
        Assert.DoesNotContain(sentinel, await Workspace.SearchAsync(sentinel, cancellationToken: Ct));
        Assert.DoesNotContain(sentinel, await Workspace.BuildContextAsync("api_key", Ct));
        Assert.True((await Tool("read_file", new { file_path = "terms.md" })).IsError);
        Assert.Contains("visible", await Workspace.SearchAsync("visible", cancellationToken: Ct));
    }

    [Fact(Skip = "Requires unprivileged symlink creation.", SkipUnless = nameof(Unix))]
    public async Task LinksAtAnyLevelIncludingDanglingLinksAreNotFollowed()
    {
        string outsideFile = Path.Combine(Outside, "outside.md");
        await File.WriteAllTextAsync(outsideFile, "off limits", Ct);
        Directory.CreateSymbolicLink(Local("linked"), Outside);
        File.CreateSymbolicLink(Local("file.md"), outsideFile);
        File.CreateSymbolicLink(Local("missing.md"), Path.Combine(Outside, "absent.md"));
        File.CreateSymbolicLink(Local("MEMORY.md"), outsideFile);
        Directory.CreateSymbolicLink(Local("memory"), Outside);
        Directory.CreateSymbolicLink(Local("skills"), Outside);
        Assert.Throws<UnauthorizedAccessException>(() => new WorkspaceService(Local("linked")));
        Assert.Throws<UnauthorizedAccessException>(() => new WorkspaceService(Local("linked/new-agent")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.ReadTextAsync("file.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.ReadBytesAsync("linked/outside.md", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.WriteBytesAsync("linked/new.md", [1], Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.AppendTextAsync("missing.md", "data", Ct));
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.DeleteFile("file.md"));
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.CreateDirectory("linked/new"));
        Assert.Throws<UnauthorizedAccessException>(() => Workspace.SaveSkill("custom", "# Custom"));
        Assert.Empty(Workspace.ListFiles(recursive: true));
        Assert.Empty(Workspace.Glob("**/*.md", cancellationToken: Ct));
        Assert.DoesNotContain("off limits", await Workspace.SearchAsync("off", cancellationToken: Ct));
        Assert.DoesNotContain("off limits", await Workspace.BuildContextAsync("off", Ct));
        Assert.Single(Directory.GetFileSystemEntries(Outside));
        Assert.Equal("off limits", await File.ReadAllTextAsync(outsideFile, Ct));
    }

    [Fact(Skip = "Exercises Linux statx and named pipes.", SkipUnless = nameof(Linux))]
    public async Task HardLinksAndPipesAreNotReadableFiles()
    {
        string outsideFile = Path.Combine(Outside, "source.md");
        await File.WriteAllTextAsync(outsideFile, "off limits", Ct);
        await RunUtility("ln", outsideFile, Local("copy.md"));
        await RunUtility("mkfifo", Local("pipe.md"));
        foreach (string name in new[] { "copy.md", "pipe.md" })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.ReadBytesAsync(name, Ct));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Workspace.WriteTextAsync(name, "data", Ct));
        }
        Assert.Empty(Workspace.ListFiles());
        Assert.Equal("off limits", await File.ReadAllTextAsync(outsideFile, Ct));

        static async Task RunUtility(string name, params string[] args)
        {
            var start = new ProcessStartInfo(name) { UseShellExecute = false };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            await process.WaitForExitAsync(Ct);
            Assert.Equal(0, process.ExitCode);
        }
    }

    [Fact]
    public async Task DisabledShellCannotBeInvokedByGuessingItsName()
    {
        var result = await Tool("execute_shell_command", new { command = "echo hello" });
        Assert.True(result.IsError);
        Assert.Contains("disabled", result.Text);
    }
}
