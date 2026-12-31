using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace.Tests;

public sealed class GuardTests : WorkspaceFixture
{
    private static ToolCall Call(string name, object args) => new("check", name, JsonSerializer.Serialize(args));

    [Fact]
    public void GuardPreservesApprovalRequirementsAndDoesNotTouchFiles()
    {
        var host = new WorkspaceService(Workspace.Root, allowShell: true);
        ToolCall[] writes =
        [
            Call("write_file", new { file_path = "new/future.md", content = "sample" }),
            Call("edit_file", new { file_path = "new/future.md", old_text = "one", new_text = "two" }),
            Call("append_file", new { file_path = "new/future.md", content = "three" }),
            Call("save_skill", new { name = "new-skill", markdown = "sample" }),
            Call("execute_shell_command", new { command = "echo sample" })
        ];
        foreach (var call in writes)
        {
            Assert.True(host.Tools.Single(tool => tool.Name == call.Name).RequiresApproval);
            Assert.Equal(WorkspaceGuardDecision.RequireApproval, host.InspectTool(call).Decision);
        }
        Assert.Equal(WorkspaceGuardDecision.Allow, host.InspectTool(Call("list_files", new { })).Decision);
        Assert.Equal(WorkspaceGuardDecision.Deny, Workspace.InspectTool(writes[^1]).Decision);
        Assert.False(Directory.Exists(Local("new")));
        Assert.False(Directory.Exists(Local("skills")));
    }

    [Theory]
    [InlineData("rm -rf /", "SAFETY_CHECKS_DESTRUCTIVE_COMMAND")]
    [InlineData("rm --recursive --force $HOME", "SAFETY_CHECKS_DESTRUCTIVE_COMMAND")]
    [InlineData("Remove-Item -Recurse C:/", "SAFETY_CHECKS_DESTRUCTIVE_COMMAND")]
    [InlineData("shutdown", "TOOL_CMD_SYSTEM_REBOOT")]
    [InlineData("sudo echo test", "TOOL_CMD_PRIVILEGE_ESCALATION")]
    [InlineData("mkfs", "TOOL_CMD_FS_DESTRUCTION")]
    [InlineData("cat .env", "FILE_GUARD")]
    [InlineData("cat ~/.qwenpaw.secret/settings.json", "FILE_GUARD")]
    [InlineData("cat secrets/private.md", "FILE_GUARD")]
    [InlineData("echo \u0001", "TOOL_CMD_CONTROL_CHARS")]
    [InlineData("echo \u00a0", "TOOL_CMD_UNICODE_WHITESPACE")]
    [InlineData("Excel.Application", "TOOL_CMD_OFFICE_COM_AUTOMATION")]
    [InlineData("systemctl restart synthetic", "TOOL_CMD_SERVICE_RESTART")]
    [InlineData("echo $IFS", "TOOL_CMD_IFS_INJECTION")]
    public void StaticInspectionDeniesDangerousCommandClassesWithoutExecutingThem(string command, string rule)
    {
        var host = new WorkspaceService(Workspace.Root, allowShell: true);
        var assessment = host.InspectTool(Call("execute_shell_command", new { command }));
        Assert.Equal(WorkspaceGuardDecision.Deny, assessment.Decision);
        Assert.Equal(rule, Assert.Single(assessment.Findings).RuleId);
        Assert.DoesNotContain(command, assessment.Findings[0].Message);
    }

    [Theory]
    [InlineData("rm temporary.md", "TOOL_CMD_DANGEROUS_RM")]
    [InlineData("mv a.md b.md", "TOOL_CMD_DANGEROUS_MV")]
    [InlineData("chmod 600 note.md", "TOOL_CMD_UNSAFE_PERMISSIONS")]
    [InlineData("curl --version", "TOOL_CMD_OUTBOUND_HTTP")]
    [InlineData("echo $(date)", "TOOL_CMD_INDIRECT_EXECUTION")]
    [InlineData("find samples -delete", "TOOL_CMD_FIND_DELETE")]
    [InlineData("mail --help", "TOOL_CMD_OUTBOUND_MAIL")]
    [InlineData("jq --rawfile data sample.md", "TOOL_CMD_JQ_FILE_FLAGS")]
    [InlineData("zmodload", "TOOL_CMD_ZSH_DANGEROUS")]
    public void RiskFindingsCannotRemoveTheNeedForUserApproval(string command, string rule)
    {
        var host = new WorkspaceService(Workspace.Root, allowShell: true);
        var assessment = host.InspectTool(Call("execute_shell_command", new { command }));
        Assert.Equal(WorkspaceGuardDecision.RequireApproval, assessment.Decision);
        Assert.Contains(assessment.Findings, finding => finding.RuleId == rule);
    }

    [Fact]
    public async Task DeniedToolsAndRuleMatchesAreEnforcedByTheExecutor()
    {
        var deny = new[] { "append_file" };
        var rules = new[] { new WorkspaceToolRule("INTERNAL", "write_file", "content", "confidential") };
        var host = new WorkspaceService(Workspace.Root, false, new(DeniedTools: deny, DenyRules: rules));
        deny[0] = "read_file";
        rules[0] = new("OTHER", "write_file", "content", "public");
        Assert.DoesNotContain(host.Tools, tool => tool.Name == "append_file");
        var blocked = Call("append_file", new { file_path = "new.md", content = "sample" });
        Assert.True((await host.ExecuteAsync(blocked, Ct)).IsError);
        var sensitive = Call("write_file", new { file_path = "new.md", content = "CONfidential details" });
        var result = host.InspectTool(sensitive);
        Assert.Equal(WorkspaceGuardDecision.Deny, result.Decision);
        Assert.Equal("INTERNAL", Assert.Single(result.Findings).RuleId);
        var denial = await host.ExecuteAsync(sensitive, Ct);
        Assert.True(denial.IsError);
        Assert.DoesNotContain("details", denial.Text);
        Assert.False(File.Exists(Local("new.md")));
        var allowed = Call("write_file", new { file_path = "new.md", content = "public" });
        Assert.False((await host.ExecuteAsync(allowed, Ct)).IsError);
        Assert.Equal("public", await host.ReadTextAsync("new.md", Ct));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"file_path\":9}")]
    [InlineData("{\"file_path\":\"a\",\"file_path\":\"b\"}")]
    [InlineData("{\"file_path\":\"a\",\"other\":true}")]
    [InlineData("{\"file_path\":\"a\",\"start_line\":\"NaN\"}")]
    [InlineData("{\"file_path\":\"../outside\"}")]
    public async Task InspectionAndExecutionBothRejectMalformedOrOutOfScopeCalls(string args)
    {
        var call = new ToolCall("bad", "read_file", args);
        Assert.Equal(WorkspaceGuardDecision.Deny, Workspace.InspectTool(call).Decision);
        Assert.True((await Workspace.ExecuteAsync(call, Ct)).IsError);
    }

    [Fact]
    public void InvalidPolicyConfigurationIsRejectedBeforeUse()
    {
        Assert.Throws<ArgumentException>(() => new WorkspaceService(Workspace.Root, false, new(Isolation: (WorkspaceIsolation)99)));
        Assert.Throws<ArgumentException>(() => new WorkspaceService(Workspace.Root, false, new(DeniedTools: ["unknown"])));
        Assert.Throws<ArgumentException>(() => new WorkspaceService(Workspace.Root, false,
            new(DenyRules: [new("UNKNOWN", "read_file", "missing", "x")])));
        Assert.Throws<ArgumentException>(() => new WorkspaceService(Workspace.Root, false,
            new(DenyRules: [new("INVALID", "read_file", "file_path", "[")])));
        Assert.Throws<ArgumentException>(() => new WorkspaceService(Workspace.Root, false, new(ProtectedPaths: ["../other"])));
        Assert.Throws<ArgumentException>(() => new WorkspaceService(Workspace.Root, false, new(ProtectedPaths: [Outside])));
    }
}
