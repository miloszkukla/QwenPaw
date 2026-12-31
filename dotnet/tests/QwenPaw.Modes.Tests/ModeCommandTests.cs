namespace QwenPaw.Modes.Tests;

public sealed class ModeCommandTests
{
    [Theory]
    [InlineData("/autopilot", WorkflowMode.Autopilot)]
    [InlineData("/ralph", WorkflowMode.Ralph)]
    [InlineData("/ultraQA", WorkflowMode.UltraQA)]
    [InlineData("/ultrawork", WorkflowMode.Ultrawork)]
    [InlineData("/team", WorkflowMode.Team)]
    public void BareModeShowsHelpAndControlActionsRemainDistinct(string slash, WorkflowMode mode)
    {
        Assert.Equal(new ModeCommand(mode, "help", null, new()), ModeCommand.Parse(slash));
        Assert.Equal(ModeCommand.Parse(slash), ModeCommand.Parse([slash[1..], "--help"]));
        foreach (var action in new[] { "help", "status", "pause", "resume", "cancel", "reset" })
        {
            var command = new ModeCommand(mode, action, null, new());
            Assert.Equal(command, ModeCommand.Parse($"  {slash} {action} "));
            Assert.Equal(command, ModeCommand.Parse([slash, action]));
            Assert.Throws<FormatException>(() => ModeCommand.Parse([slash, action, "extra"]));
        }
    }

    [Fact]
    public void LeavesUnrelatedCommandsAndOrdinaryChatAlone()
    {
        Assert.Null(ModeCommand.Parse("team build a service"));
        Assert.Null(ModeCommand.Parse("   "));
        Assert.Null(ModeCommand.Parse("/goal keep existing loops independent"));
        Assert.Null(ModeCommand.Parse("/teams 'unclosed"));
        Assert.Null(ModeCommand.Parse(Array.Empty<string>()));
        Assert.Null(ModeCommand.Parse(["//team", "a task"]));
    }

    [Fact]
    public void AutopilotAllowsExplicitStartAndOptionsOnEitherSideOfTheTask()
    {
        var command = ModeCommand.Parse("/autopilot start --skip-qa 'build  a service' --skip-validation");
        Assert.Equal(new ModeCommand(WorkflowMode.Autopilot, "start", "build  a service",
            new(SkipQa: true, SkipValidation: true)), command);
        Assert.Equal(command, ModeCommand.Parse(["autopilot", "build  a service", "--skip-qa", "--skip-validation"]));
    }

    [Fact]
    public void QuotedWordsAndLiteralSuffixNeverBecomeControlsOrFlags()
    {
        Assert.Equal("status", ModeCommand.Parse("/team 'status'")!.Objective);
        Assert.Equal("pause", ModeCommand.Parse("/team start pause")!.Objective);
        Assert.Equal("2:critic Build this", ModeCommand.Parse("/team '2:critic' Build this")!.Objective);
        var literal = ModeCommand.Parse("/ralph --no-deslop -- --critic=codex  don't strip \"quotes")!;
        Assert.Equal("--critic=codex  don't strip \"quotes", literal.Objective);
        Assert.Equal(new ModeOptions(NoDeslop: true), literal.Options);
        var quoted = ModeCommand.Parse("""/autopilot "--skip-validation" and "quote \"this\"" """)!;
        Assert.Equal("--skip-validation and quote \"this\"", quoted.Objective);
        Assert.False(quoted.Options.SkipValidation);
        Assert.Equal("resume --skip-qa", ModeCommand.Parse(["team", "--", "resume", "--skip-qa"])!.Objective);
    }

    [Theory]
    [InlineData("/ralph --critic=codex 'implement a feature'", "critic", false)]
    [InlineData("/ralph --no-deslop --critic critic implement a feature", "critic", true)]
    [InlineData("/ralph --critic=\"architect\" implement a feature", "architect", false)]
    public void ResolvesReviewRoles(string text, string reviewer, bool skip)
    {
        Assert.Equal(new ModeCommand(WorkflowMode.Ralph, "start", "implement a feature",
            new(NoDeslop: skip, Critic: reviewer)), ModeCommand.Parse(text));
    }

    [Theory]
    [InlineData("ralph", 3, "executor")]
    [InlineData("executor", 3, "executor")]
    [InlineData("2:ralph", 2, "executor")]
    [InlineData("10:codex", 10, "critic")]
    [InlineData("1:security-reviewer", 1, "security-reviewer")]
    public void TeamSpecSelectsBoundedWorkersAndResolvesAliases(string spec, int count, string role)
    {
        Assert.Equal(new ModeCommand(WorkflowMode.Team, "start", "implement tests",
            new(AgentCount: count, AgentRole: role)), ModeCommand.Parse(["team", "start", spec, "implement", "tests"]));
    }

    [Theory]
    [InlineData("--tests", "tests")]
    [InlineData("--build", "build")]
    [InlineData("--lint", "lint")]
    [InlineData("--typecheck", "typecheck")]
    public void QaFlagsSelectAnExplicitGoalWithoutNeedingATask(string flag, string goal)
    {
        var command = ModeCommand.Parse($"/ultraqa --interactive {flag}")!;
        Assert.Equal("start", command.Action);
        Assert.False(string.IsNullOrWhiteSpace(command.Objective));
        Assert.Equal(new ModeOptions(QaGoal: goal, Interactive: true), command.Options);
        Assert.Equal("tests", ModeCommand.Parse("/ultraqa start")!.Options.QaGoal);
    }

    [Fact]
    public void CustomQaIsOneOpaqueArgumentAcrossBothEntryPoints()
    {
        const string custom = """check --filter "two words" && echo $NAME""";
        var parsed = ModeCommand.Parse($"/ultraqa --interactive --custom '{custom}'");
        Assert.Equal(parsed, ModeCommand.Parse(["ultraqa", "--interactive", "--custom", custom]));
        Assert.Equal(parsed, ModeCommand.Parse($"/ultraqa --interactive --custom='{custom}'"));
        Assert.Equal(new ModeOptions(QaGoal: "custom", CustomCommand: custom, Interactive: true), parsed!.Options);
        Assert.DoesNotContain(custom, parsed.Objective!);
        Assert.Equal("two words", ModeCommand.Parse(@"/ultraqa --custom two\ words")!.Options.CustomCommand);
    }

    [Theory]
    [InlineData("/team short 'unclosed")]
    [InlineData("/team trailing\\")]
    [InlineData("/ultrawork 1234")]
    [InlineData("/autopilot start")]
    [InlineData("/autopilot --skip-qa --skip-qa do the work")]
    [InlineData("/autopilot --skip-qa=false do the work")]
    [InlineData("/ultrawork --skip-qa do the work")]
    [InlineData("/ralph --critic=unknown do the work")]
    [InlineData("/ralph --critic=executor do the work")]
    [InlineData("/ralph --critic --no-deslop do the work")]
    [InlineData("/ralph --critic=codex --critic=critic do the work")]
    [InlineData("/ultraqa --tests --build")]
    [InlineData("/ultraqa --custom --interactive")]
    [InlineData("/ultraqa --custom ''")]
    [InlineData("/ultraqa --unknown")]
    [InlineData("/team -1:executor do the work")]
    [InlineData("/team 0:executor do the work")]
    [InlineData("/team 11:executor do the work")]
    [InlineData("/team 3:unknown do the work")]
    [InlineData("/team 2: do the work")]
    [InlineData("/ultrawork do\0the work")]
    public void MalformedCommandsNeverFallBackToAStartOrMorePrivilegedRole(string text) =>
        Assert.Throws<FormatException>(() => ModeCommand.Parse(text));

    [Fact]
    public void BothEntryPointsEnforceCommandAndArgumentBudgets()
    {
        string longWord = new('a', 40001);
        Assert.Throws<FormatException>(() => ModeCommand.Parse("/team " + longWord));
        Assert.Throws<FormatException>(() => ModeCommand.Parse(["ultraqa", "--custom", longWord]));
        Assert.Throws<FormatException>(() => ModeCommand.Parse(["ultraqa", "--custom", new string('a', 4001)]));
        Assert.Throws<FormatException>(() => ModeCommand.Parse(["ultrawork", new string('a', 32001)]));
    }
}
