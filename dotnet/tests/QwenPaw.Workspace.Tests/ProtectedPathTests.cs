using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace.Tests;

public sealed class ProtectedPathTests : WorkspaceFixture
{
    private WorkspaceService Guarded(params string[] paths) =>
        new(Workspace.Root, false, new(ProtectedPaths: paths));

    [Fact]
    public void AgentInitializationSkipsProtectedTemplatesAndFolders()
    {
        var host = Guarded("PROFILE.md", "digest");
        host.InitializeAgentFiles();
        Assert.False(File.Exists(Local("PROFILE.md")));
        Assert.False(Directory.Exists(Local("digest")));
        Assert.True(File.Exists(Local("MEMORY.md")));
        Assert.True(Directory.Exists(Local("memory")));
    }

    [Fact]
    public void SkillAndShellPreflightRespectProtectedTargets()
    {
        Workspace.CreateDirectory("docs");
        var service = new WorkspaceService(Workspace.Root, true,
            new(Isolation: WorkspaceIsolation.Required, ProtectedPaths: ["skills/sketch/", "docs/private.md"]));
        var skill = new ToolCall("read", "read_skill", JsonSerializer.Serialize(new { name = "sketch" }));
        Assert.Equal(WorkspaceGuardDecision.Deny, service.InspectTool(skill).Decision);
        foreach (string command in new[] { "cat private.md", "cat ./private.md", "cat /workspace/docs/private.md" })
        {
            var shell = new ToolCall("shell", "execute_shell_command", JsonSerializer.Serialize(new { command, cwd = "docs" }));
            Assert.Equal(WorkspaceGuardDecision.Deny, service.InspectTool(shell).Decision);
        }
    }

    [Fact]
    public async Task CreateBytesOnlyPublishesNewFilesAndHonorsProtectedPaths()
    {
        var host = Guarded("blocked/");
        await host.CreateBytesAsync("new/sample.bin", [0, 1, 2], Ct);
        await Assert.ThrowsAsync<IOException>(() => host.CreateBytesAsync("new/sample.bin", [3], Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => host.CreateBytesAsync("blocked/sample.bin", [4], Ct));
        Assert.Equal(new byte[] { 0, 1, 2 }, await host.ReadBytesAsync("new/sample.bin", Ct));
        Assert.False(Directory.Exists(Local("blocked")));
    }

    [Theory]
    [InlineData("finance/private.md")]
    [InlineData("./finance//private.md")]
    [InlineData(@"finance\private.md")]
    [InlineData("FINANCE/private.md")]
    [InlineData("finance/subdirectory/note.md")]
    [InlineData("notes/example.restricted")]
    [InlineData("root.restricted")]
    [InlineData("documents/BUDGET-5.csv")]
    [InlineData("archive/precise.md")]
    public async Task ProtectedPathsBlockReadWriteAndMetadataRoutes(string path)
    {
        var policy = new[] { "finance/", "**/*.restricted", "documents/budget-?.csv", Local("archive/precise.md") };
        var service = Guarded(policy);
        policy[0] = "altered";
        await Workspace.WriteTextAsync(path, "hidden", Ct);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ReadTextAsync(path, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ReadBytesAsync(path, Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.WriteTextAsync(path, "new", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.WriteBytesAsync(path, [0], Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.AppendTextAsync(path, "new", Ct));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.WriteIfUnchangedAsync(path, "changed", "hidden", Ct));
        Assert.Throws<UnauthorizedAccessException>(() => service.MoveFile(path, "exposed.md"));
        Assert.Throws<UnauthorizedAccessException>(() => service.DeleteFile(path));
        var request = new ToolCall("read", "read_file", JsonSerializer.Serialize(new { file_path = path }));
        Assert.Equal(WorkspaceGuardDecision.Deny, service.InspectTool(request).Decision);
        Assert.True((await service.ExecuteAsync(request, Ct)).IsError);
        Assert.Equal("hidden", await Workspace.ReadTextAsync(path, Ct));
    }

    [Fact]
    public async Task DirectoryTraversalHidesProtectedNamesContentAndFutureTargets()
    {
        await Workspace.WriteTextAsync("private/notes.md", "secret-marker", Ct);
        await Workspace.WriteTextAsync("public/hidden.restricted", "secret-marker", Ct);
        await Workspace.WriteTextAsync("public/readme.md", "safe-marker", Ct);
        var host = Guarded("private/", "**/*.restricted", "future/locked");
        var entries = host.ListFiles(recursive: true);
        Assert.Equal(new[] { "public", "public/readme.md" }, entries.Select(item => item.Path));
        Assert.Equal("public/readme.md", Assert.Single(host.Glob("**/*", cancellationToken: Ct)));
        Assert.DoesNotContain("secret-marker", await host.SearchAsync("marker", cancellationToken: Ct));
        Assert.Throws<UnauthorizedAccessException>(() => host.ListFiles("private"));
        Assert.Throws<UnauthorizedAccessException>(() => host.CreateDirectory("future/locked"));
        Assert.Throws<UnauthorizedAccessException>(() => host.MoveFile("public/readme.md", "future/locked/note.md"));
        Assert.False(Directory.Exists(Local("future")));
    }

    [Fact]
    public async Task MemorySearchContextAndSkillsHonorAdditionalProtections()
    {
        await Workspace.WriteTextAsync("MEMORY.md", "private context marker", Ct);
        await Workspace.WriteTextAsync("memory/day.md", "private note marker", Ct);
        await Workspace.WriteTextAsync("digest/public.md", "public marker", Ct);
        const string skill = "---\nname: sketch\ndescription: Drawing\n---\n\nUse a pencil.";
        Workspace.SaveSkill("sketch", skill);
        Workspace.SetSkillEnabled("sketch", true);
        var guarded = Guarded("MEMORY.md", "memory/", "skills/sketch/");
        Assert.DoesNotContain("private", await guarded.BuildContextAsync("marker", Ct));
        var found = await guarded.SearchMemoryAsync("marker", cancellationToken: Ct);
        Assert.Equal("digest/public.md", Assert.Single(found).Path);
        Assert.DoesNotContain(guarded.ListSkills(), item => item.Name == "sketch");
        Assert.Throws<UnauthorizedAccessException>(() => guarded.SaveSkill("sketch", skill));
        Assert.Throws<UnauthorizedAccessException>(() => guarded.DeleteSkill("sketch"));
        Assert.Equal(skill, Workspace.ReadSkill("sketch"));
    }

    [Fact]
    public async Task InstalledFilePolicyDisallowsUnconfinedCommandsEvenWhenApproved()
    {
        var protectedHost = new WorkspaceService(Workspace.Root, true, new(ProtectedPaths: ["finance/"]));
        var call = new ToolCall("shell", "execute_shell_command", "{\"command\":\"echo test\"}");
        var result = protectedHost.InspectTool(call);
        Assert.Equal(WorkspaceGuardDecision.Deny, result.Decision);
        Assert.Equal("ISOLATION_REQUIRED", Assert.Single(result.Findings).RuleId);
        Assert.True((await protectedHost.ExecuteAsync(call, Ct)).IsError);
    }
}
