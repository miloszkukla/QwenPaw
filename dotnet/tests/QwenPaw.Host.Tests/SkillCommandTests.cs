using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

namespace QwenPaw.Host.Tests;

public sealed partial class HostTests
{
    private const string SkillText = "---\nname: audit\ndescription: Check a table\n---\nCompare the totals for INDIGO-708.";

    private ChatSpec EnableAudit()
    {
        var workspace = _host.Workspace("default");
        workspace.SaveSkill("audit", SkillText);
        workspace.SetSkillEnabled("audit", true);
        return _host.CreateChat("default");
    }

    [Theory]
    [InlineData("/audit")]
    [InlineData("/[ Audit ]")]
    [InlineData("/audit   ")]
    public async Task PreviewReturnsLocalMetadataWithoutReadingInstructionsIntoTheChat(string input)
    {
        var chat = EnableAudit();
        var listing = await _host.ChatCommandAsync(chat, "/skills", Token);
        Assert.Contains("/[audit]", listing);
        var preview = await _host.ChatCommandAsync(chat, input, Token);
        Assert.Contains("Check a table", preview);
        Assert.Contains(Path.Combine("audit", "SKILL.md"), preview);
        Assert.DoesNotContain("INDIGO", preview);
        Assert.Empty(_host.Store.History(chat.Id));
        Assert.False(_loop.Started.Task.IsCompleted);
    }

    [Theory]
    [InlineData("/[audit]Check monthly totals", true)]
    [InlineData("/AUDIT\tCheck monthly totals", true)]
    [InlineData("/audit Check monthly totals", false)]
    public async Task DirectSkillIsAPairedToolRoundBeforeTheFirstModelStep(string input, bool scroll)
    {
        var chat = EnableAudit();
        new ScrollOptions(Enabled: scroll).Save(_host.Store, chat.AgentId);
        Assert.Null(await _host.ChatCommandAsync(chat, input, Token));
        var run = await _host.StartTurn(chat.Id, input).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, run.State);
        var saved = _host.Store.History(chat.Id);
        Assert.Equal(4, saved.Count);
        Assert.Equal(input, Assert.Single(saved, m => m.IsRequest).Text);
        var call = Assert.Single(saved[1].ToolCalls!);
        Assert.Equal("read_skill", call.Name);
        Assert.Equal(call.Id, saved[2].ToolCallId);
        Assert.Equal(SkillText, saved[2].Text);
        Assert.Equal(SkillText, Assert.Single(_loop.Input, m => m.ToolName == "read_skill").Text);
        Assert.Equal(input, Assert.Single(_loop.Input, m => m.IsRequest).Text);
        Assert.Contains(_loop.Input, m => m.Role == Role.System && m.Text.Contains("skills/audit/"));
    }

    [Fact]
    public async Task BracketsResolveNameConflictsAndLiteralSlashesNeverRunTheSkill()
    {
        var chat = EnableAudit();
        var workspace = _host.Workspace(chat.AgentId);
        workspace.SaveSkill("model", "Inspect a model.");
        workspace.SetSkillEnabled("model", true);
        Assert.Null(_host.ResolveSkill(chat, "/model info"));
        Assert.Equal("model", _host.ResolveSkill(chat, "/[model] info")!.Name);
        Assert.Null(_host.ResolveSkill(chat, "/unknown prompt"));
        Assert.Throws<ArgumentException>(() => _host.ResolveSkill(chat, "/[unknown] prompt"));
        Assert.Throws<ArgumentException>(() => _host.ResolveSkill(chat, "/[audit"));
        Assert.Null(await _host.ChatCommandAsync(chat, "//audit test", Token));
        await _host.StartTurn(chat.Id, "//audit test").Completion.WaitAsync(Token);
        Assert.Equal("/audit test", Assert.Single(_loop.Input, m => m.IsRequest).Text);
        Assert.DoesNotContain(_loop.Input, m => m.ToolName == "read_skill");
    }

    [Fact]
    public async Task FilesCanProvideTheTaskAndSurviveTheDirectInvocation()
    {
        var chat = EnableAudit();
        var attachment = new Attachment("numbers.csv", "text/csv", "MSwyCg==");
        var run = await _host.StartTurn(chat.Id, "/[audit]", [attachment]).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, run.State);
        Assert.Equal(attachment, Assert.Single(Assert.Single(_loop.Input, m => m.IsRequest).Attachments!));
        Assert.Single(_loop.Input, m => m.ToolName == "read_skill");
    }

    [Fact]
    public void RestrictedModesOrEditedSkillsCannotSilentlyContinueToTheModel()
    {
        var chat = EnableAudit();
        const string input = "/audit check";
        foreach (var options in new RunOptions[] { new(EnableTools: false), new(Interactive: false),
            new(IncludeWorkspace: false), new(IncludeWorkspaceContext: false), RunOptions.ScrollOnly() })
            Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, input, options: options));
        _host.SaveAgent(_host.Agent(chat.AgentId) with { DisabledTools = ["read_skill"] });
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, input));
        _host.Workspace(chat.AgentId).SaveSkill("audit", SkillText + " Changed.");
        Assert.Throws<InvalidOperationException>(() => _host.ResolveSkill(chat, input));
        Assert.Empty(_host.Store.History(chat.Id));
        Assert.False(_loop.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task SkillOnlyLeavesTheReviewedRequestAndNoAutomaticContextOrModelTools()
    {
        var chat = EnableAudit();
        await _host.Workspace("default").WriteTextAsync("AGENTS.md", "PRIVATE-WORKSPACE-HINT", Token);
        var run = await _host.StartTurn(chat.Id, "/audit check", options: RunOptions.SkillOnly(false)).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Completed, run.State);
        Assert.Empty(_loop.Tools);
        Assert.DoesNotContain(_loop.Input, m => m.Text.Contains("PRIVATE-WORKSPACE-HINT"));
        Assert.Equal(SkillText, Assert.Single(_loop.Input, m => m.ToolName == "read_skill").Text);
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, "just text", options: RunOptions.SkillOnly()));
        Assert.Throws<InvalidOperationException>(() => _host.StartTurn(chat.Id, "/goal write a note", options: RunOptions.SkillOnly()));
        Assert.Single(_host.Store.Runs(chat.Id));
    }

    [Fact]
    public async Task SkillOnlyCannotBypassAWorkspaceRuleOrOfferAnotherToolToAMisbehavingTransport()
    {
        var chat = EnableAudit();
        _loop.Call = new("bad", "list_files", "{}");
        await _host.StartTurn(chat.Id, "/audit check", options: RunOptions.SkillOnly()).Completion.WaitAsync(Token);
        Assert.True(_loop.Result!.IsError);
        _host.SaveSecurity("default", new(DenyRules: [new("private", "read_skill", "name", "^audit$")]));
        var denied = await _host.StartTurn(chat.Id, "/audit check", options: RunOptions.SkillOnly()).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Failed, denied.State);
        Assert.Contains("private", denied.Error);
    }

    [Fact]
    public async Task DeniedSkillLeavesAReceiptAndNeverReachesTheModel()
    {
        var chat = EnableAudit();
        _host.SaveSecurity("default", new(DenyRules: [new("private", "read_skill", "name", "^audit$")]));
        var run = await _host.StartTurn(chat.Id, "/audit check").Completion.WaitAsync(Token);
        Assert.Equal(RunState.Failed, run.State);
        Assert.False(_loop.Started.Task.IsCompleted);
        var receipt = Assert.Single(_host.Store.History(chat.Id), m => m.ToolName == "read_skill");
        Assert.True(receipt.IsError);
        Assert.Contains("private", receipt.Text);
        Assert.DoesNotContain("INDIGO", receipt.Text);
    }

    [Fact]
    public async Task DirectInvocationUsesTheToolBudgetAndRechecksTheEnabledDigest()
    {
        var chat = EnableAudit();
        var empty = await _host.StartTurn(chat.Id, "/audit check", options: new(MaxToolCalls: 0)).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Failed, empty.State);
        Assert.Contains("budget", empty.Error);
        var selected = _host.ResolveSkill(chat, "/audit check")!;
        _host.Workspace("default").SaveSkill("audit", SkillText + " Edited during execution.");
        var edited = await _host.Runtime.Start(chat.Id, "/audit check",
            options: new() { RequiredSkill = new(selected.Name) }).Completion.WaitAsync(Token);
        Assert.Equal(RunState.Failed, edited.State);
        Assert.False(_loop.Started.Task.IsCompleted);
        Assert.All(_host.Store.History(chat.Id), m => Assert.DoesNotContain("INDIGO", m.Text));
    }
}
