using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QwenPaw.Coding.Tests;

public sealed partial class TurnProjectTests
{
    private static string Worktree(string checkout, string owner, string id = "turn-checkout")
    {
        var record = Directory.CreateDirectory(Path.Combine(owner, ".git", "worktrees", id)).FullName;
        var marker = Path.Combine(checkout, ".git");
        File.WriteAllText(marker, $"gitdir: {record}\n");
        File.WriteAllText(Path.Combine(record, "gitdir"), marker + "\n");
        File.WriteAllText(Path.Combine(record, "commondir"), "../..\n");
        return record;
    }

    [Fact]
    public async Task ReciprocalExternalCheckoutWorksUntilItsRecordChanges()
    {
        string admin = Worktree(Root, Workspace);
        Write("src/source.cs", "original");
        var editor = Turn();
        var original = await editor.OpenTextAsync("src/source.cs", Ct);
        var saved = await editor.SaveTextAsync(original, "first", Ct);
        Assert.Equal("first", File.ReadAllText(FileAt("src/source.cs")));
        Assert.Equal("src", Assert.Single((await editor.BrowseAsync("", Ct)).Entries).Name);
        Directory.Move(admin, Local("moved-record"));
        Worktree(Root, Workspace);
        await Assert.ThrowsAsync<ProjectFileConflictException>(() => editor.SaveTextAsync(saved, "bad", Ct));
        Assert.Equal("first", File.ReadAllText(FileAt("src/source.cs")));

        var reopened = Turn();
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(other, ".git"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => reopened.OpenTextAsync("src/source.cs", Ct));
        Assert.Throws<UnauthorizedAccessException>(() => Turn());
    }

    [Theory]
    [InlineData("profile")]
    [InlineData("other")]
    [InlineData("parent")]
    [InlineData("private")]
    public void ExternalCheckoutCannotReferBackToAForbiddenRepository(string where)
    {
        var owner = where switch
        {
            "profile" => profile,
            "other" => other,
            "parent" => Directory.GetParent(profile)!.FullName,
            _ => Directory.CreateDirectory(Local(".codex/managed")).FullName
        };
        Worktree(Root, owner);
        Assert.Throws<UnauthorizedAccessException>(() => Turn());
    }

    [Fact]
    public void AmbiguousAndRelativePointersAreDeniedForTurnHandles()
    {
        var record = Worktree(Root, Workspace);
        File.WriteAllText(FileAt(".git"), $"gitdir: {Path.Combine(record, "unused", "..")}\n");
        Assert.Throws<UnauthorizedAccessException>(() => Turn());
        File.WriteAllText(FileAt(".git"), $"gitdir: {Path.GetRelativePath(Root, record)}\n");
        Assert.Throws<ArgumentException>(() => Turn());
        Worktree(Root, Workspace);
        File.WriteAllText(Path.Combine(record, "gitdir"), Path.Combine(Root, "unused", "..", ".git"));
        Assert.Throws<UnauthorizedAccessException>(() => Turn());
    }

    [Fact]
    public void MalformedUtf8InAWorktreePointerCannotAliasAReplacementCharacterDirectory()
    {
        string owner = Directory.CreateDirectory(Local("owner-\uFFFD")).FullName;
        Worktree(Root, owner);
        string marker = FileAt(".git");
        string[] parts = File.ReadAllText(marker).Split('\uFFFD');
        var encoding = System.Text.Encoding.UTF8;
        File.WriteAllBytes(marker, [.. encoding.GetBytes(parts[0]), 0xff, .. encoding.GetBytes(parts[1])]);
        Assert.Throws<InvalidDataException>(() => Turn());
    }

    [Theory]
    [InlineData(".git")]
    [InlineData("commondir")]
    [InlineData("gitdir")]
    public void LinkedMetadataCannotSupplyReciprocalPointers(string name)
    {
        if (OperatingSystem.IsWindows()) return;
        var admin = Worktree(Root, Workspace);
        string file = name == ".git" ? FileAt(name) : Path.Combine(admin, name);
        string alias = Local("pointer");
        Assert.Equal(0, link(file, alias));
        Assert.Throws<UnauthorizedAccessException>(() => Turn());
        File.Delete(file);
        File.CreateSymbolicLink(file, alias);
        Assert.Throws<UnauthorizedAccessException>(() => Turn());
    }

    [Fact]
    public async Task CodexExceptionRequiresAnExactCheckoutWithAnExternalOwnerInsideAnIsolatedHome()
    {
        if (OperatingSystem.IsWindows()) return;
        const string key = "QWENPAW_TEST_PROJECT_TURN_HOME";
        if (Environment.GetEnvironmentVariable(key) is { } isolatedHome)
        {
            Assert.True(Guid.TryParseExact(Path.GetFileName(isolatedHome), "N", out _));
            Assert.StartsWith("paw-coding-", Directory.GetParent(isolatedHome)!.Name);
            Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                Directory.GetParent(isolatedHome)!.Parent!.FullName);
            Assert.Equal(isolatedHome, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            var codex = Directory.CreateDirectory(Path.Combine(isolatedHome, ".codex")).FullName;
            var trees = Directory.CreateDirectory(Path.Combine(codex, "worktrees")).FullName;
            var slot = Directory.CreateDirectory(Path.Combine(trees, "abcd")).FullName;
            var checkout = Directory.CreateDirectory(Path.Combine(slot, "project")).FullName;
            var session = Directory.CreateDirectory(Path.Combine(codex, "sessions", "fixture")).FullName;
            foreach (var path in new[] { codex, trees, slot, session, checkout })
                Assert.Throws<UnauthorizedAccessException>(() => Turn(path));

            Worktree(checkout, Root);
            var project = Turn(checkout);
            var src = Directory.CreateDirectory(Path.Combine(checkout, "src")).FullName;
            await project.CreateTextAsync("src/Program.cs", "sample", Ct);
            Assert.Equal("sample", (await project.OpenTextAsync("src/Program.cs", Ct)).Text);
            Assert.Throws<UnauthorizedAccessException>(() => Turn(src));
            foreach (var relative in new[] { ".codex/state.json", ".git", ".qwenpaw/state.md", "auth.json" })
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => project.OpenTextAsync(relative, Ct));
            var forged = Directory.CreateDirectory(Path.Combine(slot, "forged")).FullName;
            Worktree(forged, other);
            Assert.Throws<UnauthorizedAccessException>(() => Turn(forged));
            return;
        }

        // Give the child test its own HOME. The parent never reads a real Codex profile or changes its environment.
        var home = Directory.CreateDirectory(Local(Guid.NewGuid().ToString("N"))).FullName;
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet"));
        var start = new ProcessStartInfo(dotnet)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(TurnProjectTests).Assembly.Location);
        start.ArgumentList.Add($"--Tests:{typeof(TurnProjectTests).FullName}.{nameof(CodexExceptionRequiresAnExactCheckoutWithAnExternalOwnerInsideAnIsolatedHome)}");
        start.Environment["HOME"] = home;
        start.Environment["DOTNET_CLI_HOME"] = home;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_GENERATE_ASPNET_CERTIFICATE"] = "false";
        start.Environment[key] = home;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync(Ct);
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        try { await process.WaitForExitAsync(Ct).WaitAsync(TimeSpan.FromSeconds(60), Ct); }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        Assert.True(process.ExitCode == 0, await stdout + await stderr);
        Assert.Equal("sample", File.ReadAllText(Path.Combine(home, ".codex", "worktrees", "abcd", "project", "src", "Program.cs")));
    }
}
