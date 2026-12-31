using QwenPaw.Core;

namespace QwenPaw.Plugins.Tests;

public sealed class GrantTests : PluginFixture
{
    [Fact]
    public async Task TrustEnablementAndToolGrantsAreSeparateAndPersist()
    {
        Install();
        Assert.Throws<UnauthorizedAccessException>(() => Catalog.SetEnabled(Agent, Plugin, true));
        Assert.Throws<UnauthorizedAccessException>(() => Catalog.SetToolEnabled(Agent, Plugin, "echo", true));
        Assert.Throws<UnauthorizedAccessException>(() => Catalog.Configure(Agent, Plugin, "{}"));
        var inspected = Catalog.Inspect(Agent, Plugin);
        Assert.Throws<InvalidOperationException>(() => Catalog.Trust(Agent, Plugin, new string('a', 64)));
        Catalog.Trust(Agent, Plugin, inspected.Revision);
        Assert.True(Catalog.Inspect(Agent, Plugin).Trusted);
        Assert.False(Catalog.Inspect(Agent, Plugin).Enabled);
        Catalog.SetEnabled(Agent, Plugin, true);
        Assert.Empty(await Catalog.BindToolsAsync(Chat, Ct));
        Catalog.SetToolEnabled(Agent, Plugin, "echo", true);
        Assert.Throws<ArgumentException>(() => Catalog.SetToolEnabled(Agent, Plugin, "undeclared", true));
        var restarted = new PluginCatalog(Sources, State);
        var binding = Assert.Single(await restarted.BindToolsAsync(Chat, Ct));
        Assert.True(binding.Definition.RequiresApproval);
        Assert.Equal(inspected.Tools.Single(x => x.Name == "echo").QualifiedName, binding.Definition.Name);
        Assert.False(File.Exists(Marker));
        restarted.SetToolEnabled(Agent, Plugin, "echo", false);
        Assert.Empty(await Catalog.BindToolsAsync(Chat, Ct));
    }

    [Fact]
    public void RevokingAnAgentAlsoRemovesGrantsForAnUnavailablePackage()
    {
        Install();
        Activate(Catalog);
        Activate(Catalog, agent: "agent-b");
        Directory.Move(Sources, Sources + "-offline");
        Catalog.RevokeAllTrust(Agent);
        Directory.Move(Sources + "-offline", Sources);
        Assert.False(Catalog.Inspect(Agent, Plugin).Trusted);
        Assert.True(Catalog.Inspect("agent-b", Plugin).Trusted);
    }

    [Fact]
    public async Task AgentSettingsAreIndependentAndPrivate()
    {
        Install();
        Activate(Catalog);
        Catalog.Configure(Agent, Plugin, """{"prefix":"Agent A: "}""");
        const string other = "agent-b";
        var second = ChatSpec.Create(other);
        Assert.Empty(await Catalog.BindToolsAsync(second, Ct));
        Assert.False(Catalog.Inspect(other, Plugin).Trusted);
        Assert.Throws<UnauthorizedAccessException>(() => Catalog.GetConfiguration(other, Plugin));
        Activate(Catalog, agent: other);
        Assert.Equal("{}", Catalog.GetConfiguration(other, Plugin));
        Catalog.Configure(other, Plugin, """{"prefix":"Agent B: "}""");
        var firstTool = Assert.Single(await Catalog.BindToolsAsync(Chat, Ct));
        var secondTool = Assert.Single(await Catalog.BindToolsAsync(second, Ct));
        Assert.Equal("Agent A: Hi", (await firstTool.Execute(Call(firstTool, "Hi"), Ct)).Text);
        Assert.Equal("Agent B: Hi", (await secondTool.Execute(Call(secondTool, "Hi"), Ct)).Text);
        Catalog.RevokeTrust(Agent, Plugin);
        Assert.False(Catalog.Inspect(Agent, Plugin).Trusted);
        Assert.True(Catalog.Inspect(other, Plugin).Trusted);
    }

    [Theory]
    [InlineData("""{"enabled":true}""")]
    [InlineData("""{"test_key":"credential"}""")]
    [InlineData("""{"password":"credential"}""")]
    [InlineData("""{"nested":{"apiKey":"credential"}}""")]
    [InlineData("""{"nested":[{"access_token":"credential"}]}""")]
    [InlineData("""[]""")]
    public void FrameworkAndSecretFieldsStayOutOfSettings(string value)
    {
        Install();
        Activate(Catalog);
        Assert.Throws<InvalidDataException>(() => Catalog.Configure(Agent, Plugin, value));
        Assert.Equal("{}", Catalog.GetConfiguration(Agent, Plugin));
        Assert.DoesNotContain("credential", File.ReadAllText(Assert.Single(Directory.GetFiles(State, "*.json", SearchOption.AllDirectories))));
    }

    [Fact]
    public async Task SecretIsReadOnlyAfterValidationAndRedactedFromWorkerOutput()
    {
        Install();
        int reads = 0;
        var catalog = new PluginCatalog(Sources, State, (agent, plugin, name, _) =>
        {
            Assert.Equal(Agent, agent);
            Assert.Equal(Plugin, plugin);
            Assert.Equal("test_key", name);
            reads++;
            return ValueTask.FromResult<string?>("fixture-secret-value");
        });
        Activate(catalog);
        var binding = Assert.Single(await catalog.BindToolsAsync(Chat, Ct));
        Assert.True((await binding.Execute(Call(binding, ""), Ct)).IsError);
        Assert.Equal(0, reads);
        var result = await binding.Execute(Call(binding, "secret"), Ct);
        Assert.False(result.IsError, result.Text);
        Assert.Equal("[redacted]", result.Text);
        Assert.Equal(1, reads);
        string state = File.ReadAllText(Assert.Single(Directory.GetFiles(State, "*.json", SearchOption.AllDirectories)));
        Assert.DoesNotContain("fixture-secret-value", state);
        Assert.DoesNotContain("fixture-secret-value", catalog.Inspect(Agent, Plugin).ToString());
    }

    [Fact]
    public async Task AnySourceChangeInvalidatesTheReviewedRevisionAndToolBindings()
    {
        var tool = await FixtureBindingAsync();
        var previous = Catalog.Inspect(Agent, Plugin);
        File.WriteAllText(SourceFile("additional.dat"), "A new dependency.");
        var changed = Catalog.Inspect(Agent, Plugin);
        Assert.NotEqual(previous.Revision, changed.Revision);
        Assert.False(changed.Trusted);
        Assert.False(changed.Enabled);
        Assert.Throws<InvalidOperationException>(() => Catalog.Trust(Agent, Plugin, previous.Revision));
        Assert.True((await tool.Execute(Call(tool, "stale"), Ct)).IsError);
        Catalog.Trust(Agent, Plugin, changed.Revision);
        Assert.Empty(await Catalog.BindToolsAsync(Chat, Ct));
        Assert.Equal("{}", Catalog.GetConfiguration(Agent, Plugin));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task ReenabledOrReconfiguredPluginsRequireAFreshBinding()
    {
        var tool = await FixtureBindingAsync();
        Catalog.SetEnabled(Agent, Plugin, false);
        Catalog.SetEnabled(Agent, Plugin, true);
        Assert.True((await tool.Execute(Call(tool, "stale"), Ct)).IsError);
        var rebound = Assert.Single(await Catalog.BindToolsAsync(Chat, Ct));
        Catalog.Configure(Agent, Plugin, """{"prefix":"new"}""");
        Assert.True((await rebound.Execute(Call(rebound, "stale"), Ct)).IsError);
        var last = Assert.Single(await Catalog.BindToolsAsync(Chat, Ct));
        Catalog.RevokeTrust(Agent, Plugin);
        Assert.True((await last.Execute(Call(last, "stale"), Ct)).IsError);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task RevocationCancelsAnInProgressWorker()
    {
        var tool = await FixtureBindingAsync(timeout: 30);
        var completion = tool.Execute(Call(tool, "delay"), Ct);
        await WaitForToolAsync();
        new PluginCatalog(Sources, State).RevokeTrust(Agent, Plugin);
        var result = await completion.WaitAsync(TimeSpan.FromSeconds(5), Ct);
        Assert.True(result.IsError);
        Assert.Contains("revoked", result.Text);
        Assert.Empty(await Catalog.BindToolsAsync(Chat, Ct));
        Assert.False(Directory.Exists(File.ReadLines(Marker).First().Split('|')[1]));
    }
}
