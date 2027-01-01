using System.Text;
using System.Text.Json;
using QwenPaw.Host;
using QwenPaw.Workspace;

namespace QwenPaw.Diagnostics.Tests;

public sealed partial class DoctorTests
{
    [Fact]
    public async Task ExplicitlyDeniedShellCommandsDoNotTriggerIsolationWarnings()
    {
        await using var host = Ready();
        host.SaveAgent(host.CurrentAgent with { ShellEnabled = true, DisabledTools = ["execute_shell_command"] });
        var disabled = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(disabled, "workspace.policy", DoctorStatus.Pass);
        host.SaveAgent(host.CurrentAgent with { DisabledTools = null });
        host.SaveSecurity("default", new WorkspaceSecurityOptions(DeniedTools: ["execute_shell_command"]));
        var denied = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(denied, "workspace.policy", DoctorStatus.Pass);
    }

    [Fact]
    public async Task ChangedSkillIsFlaggedButItsReviewIsNeverRefreshed()
    {
        const string name = "doctor-private";
        await using var host = Ready();
        var workspace = host.Workspace("default");
        workspace.SaveSkill(name, "---\nname: " + name + "\n---\n# " + Secret);
        workspace.SetSkillEnabled(name, true);
        var original = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(original, "skill.files", DoctorStatus.Pass);
        Assert.DoesNotContain(original.Findings, f => f.Code == "skill.review");

        var file = Path.Combine(workspace.Root, "skills", name, "SKILL.md");
        await File.AppendAllTextAsync(file, "\nChanged " + Secret, Token);
        var before = Fingerprint();
        var changed = await PawDoctor.InspectAsync(host, cancellationToken: Token);

        Status(changed, "skill.review", DoctorStatus.Warning);
        Assert.Equal(before, Fingerprint());
        Assert.False(Assert.Single(workspace.ListSkills(), s => s.Name == name).Enabled);
        Redacted(changed);
    }

    [Theory]
    [InlineData("front-matter")]
    [InlineData("missing")]
    [InlineData("builtin")]
    [InlineData("manifest")]
    [InlineData("manifest-duplicates")]
    [InlineData("binary")]
    [InlineData("oversized")]
    public async Task InvalidSkillsNeverLeakContents(string kind)
    {
        await using var host = Ready();
        string path = host.Workspace("default").Root;
        string folder = Path.Combine(path, "skills", kind == "builtin" ? "file_reader" : Secret);
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "SKILL.md");
        if (kind != "missing")
        {
            byte[] data = kind switch
            {
                "front-matter" => Encoding.UTF8.GetBytes("---\nname: different\n---\n" + Secret),
                "binary" => [1, 0, 3],
                "oversized" => new byte[256 * 1024 + 1],
                _ => Encoding.UTF8.GetBytes("# " + Secret)
            };
            await File.WriteAllBytesAsync(file, data, Token);
        }
        if (kind == "manifest") await File.WriteAllTextAsync(Path.Combine(path, "skill.json"), "{bad-" + Secret, Token);
        if (kind == "manifest-duplicates")
            await File.WriteAllTextAsync(Path.Combine(path, "skill.json"), """{"skills":{},"skills":{}}""", Token);
        var before = Fingerprint();
        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(report, "skill.files", DoctorStatus.Error);
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }

    [Fact]
    public async Task PersonaSelectionAndShellPolicyProduceIndependentFindings()
    {
        await using var host = Ready();
        host.SaveAgent(host.CurrentAgent with { ShellEnabled = true });
        host.Store.SetSetting("persona:default", JsonSerializer.Serialize(new AgentPersona([Secret + ".md"]), PawHost.Json));
        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(report, "workspace.policy", DoctorStatus.Warning);
        Status(report, "workspace.persona", DoctorStatus.Warning);
        Redacted(report);

        host.SaveSecurity("default", new WorkspaceSecurityOptions(WorkspaceIsolation.Required));
        host.Store.SetSetting("persona:default", JsonSerializer.Serialize(new AgentPersona(["../" + Secret + ".md"]), PawHost.Json));
        var blocked = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(blocked, "workspace.policy", DoctorStatus.Pass);
        Status(blocked, "workspace.persona", DoctorStatus.Error);
        Redacted(blocked);
    }

    [Fact]
    public async Task ExplicitlyRestrictedPersonaIsNotTreatedAsMissing()
    {
        await using var host = Ready();
        host.SavePersona("default", new AgentPersona([]));
        var report = await PawDoctor.InspectAsync(host, cancellationToken: Token);
        Status(report, "workspace.persona", DoctorStatus.Skipped);
        Assert.True(report.Healthy, report.Format());
    }

    [Fact]
    public async Task PermissionChecksDoNotUseWriteProbesOrChangeModes()
    {
        if (OperatingSystem.IsWindows()) return;
        await using (var host = Ready()) { }
        var original = File.GetUnixFileMode(Root);
        try
        {
            File.SetUnixFileMode(Root, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var before = Fingerprint();
            var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);
            Status(report, "profile.permissions", DoctorStatus.Warning);
            Status(report, "storage.history", DoctorStatus.Pass);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserExecute, File.GetUnixFileMode(Root));
            Assert.Equal(before, Fingerprint());
        }
        finally { File.SetUnixFileMode(Root, original); }
    }

    [Fact]
    public async Task LinkedRootsAndParentDirectoriesAreRejected()
    {
        if (OperatingSystem.IsWindows()) return;
        await using (var host = Ready()) { }
        string alias = Path.Combine(_temp.FullName, "alias");
        Directory.CreateSymbolicLink(alias, Root);
        var report = await PawDoctor.InspectAsync(alias, cancellationToken: Token);
        Status(report, "profile.directory", DoctorStatus.Error);
        var child = await PawDoctor.InspectAsync(Path.Combine(alias, "workspaces"), cancellationToken: Token);
        Status(child, "profile.directory", DoctorStatus.Error);
        Redacted(report);
        Redacted(child);
    }

    [Theory]
    [InlineData("qwenpaw.db")]
    [InlineData("qwenpaw.db-shm")]
    [InlineData("qwenpaw.db-wal")]
    [InlineData("qwenpaw.db-journal")]
    [InlineData("jobs.json")]
    [InlineData("skill.json")]
    [InlineData("SKILL.md")]
    public async Task LinkedInputsAreNeverFollowed(string file)
    {
        if (OperatingSystem.IsWindows()) return;
        string workspace;
        await using (var host = Ready()) workspace = host.Workspace("default").Root;
        string path = file switch
        {
            "skill.json" => Path.Combine(workspace, file),
            "SKILL.md" => Path.Combine(workspace, "skills", Secret, file),
            _ => Path.Combine(Root, file)
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string target = Path.Combine(_temp.FullName, "outside.md");
        if (File.Exists(path)) File.Move(path, target);
        else await File.WriteAllTextAsync(target, "# " + Secret, Token);
        var content = await File.ReadAllBytesAsync(target, Token);
        File.CreateSymbolicLink(path, target);
        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        var code = file switch
        {
            "jobs.json" => "schedule.file",
            "SKILL.md" or "skill.json" => "skill.files",
            _ => "storage.history"
        };
        Status(report, code, DoctorStatus.Error);
        Assert.NotNull(new FileInfo(path).LinkTarget);
        Assert.Equal(content, await File.ReadAllBytesAsync(target, Token));
        Redacted(report);
    }
}
