namespace QwenPaw.Plugins.Tests;

public sealed class DiscoveryTests : PluginFixture
{
    private string Add(string folder, string manifest)
    {
        string directory = Directory.CreateDirectory(Path.Combine(Sources, folder)).FullName;
        File.WriteAllText(Path.Combine(directory, "plugin.json"), manifest);
        return directory;
    }

    [Fact]
    public void ScanIsPassiveAndRecognizesSdkAndLegacyMetadata()
    {
        Install();
        Add("legacy", """
            {"id":"legacy", "version":"1.0", "name":{"zh-CN":"旧版"},
             "entry":{"frontend":"ui.js"}}
            """);
        string python = Add("sdk", """
            {"id":"hello-sdk","name":"Hello SDK","version":"1.0.0","entry":{"backend":"main.py"},
             "sdk":{"version":"1.2.0","capabilities":["tools","storage","logging"]}}
            """);
        File.WriteAllText(Path.Combine(python, "main.py"), "This module is never imported.");
        Add("broken", """{"id":"broken","id":"duplicate","version":"2"}""");
        Add("broken-json", "{");
        var scan = Catalog.Discover(Agent);
        Assert.Equal(3, scan.Plugins.Count);
        Assert.Equal(2, scan.Issues.Count);
        var native = scan.Plugins.Single(x => x.Id == Plugin);
        Assert.Equal("Demo", native.Name);
        Assert.True(native.Runnable);
        Assert.False(native.Trusted);
        Assert.False(native.Enabled);
        Assert.Equal(64, native.Revision.Length);
        Assert.Equal(2, native.Tools.Count);
        Assert.All(native.Tools, tool => Assert.False(tool.Enabled));
        Assert.False(Catalog.Inspect(Agent, "hello-sdk").Runnable);
        Assert.Equal("tool", Catalog.Inspect(Agent, "hello-sdk").Type);
        Assert.Equal("frontend", Catalog.Inspect(Agent, "legacy").Type);
        Assert.Equal("旧版", Catalog.Inspect(Agent, "legacy").Name);
        var passive = Catalog.Inspect(Agent, "hello-sdk");
        Assert.Throws<InvalidOperationException>(() => Catalog.Trust(Agent, passive.Id, passive.Revision));
        Assert.False(Directory.Exists(State));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void HiddenDisabledPreparedAndUninstalledSourcesStayUnavailable()
    {
        Add(".hidden", Manifest());
        Add("old.disabled", Manifest());
        var prepared = Add("pending", Manifest());
        File.WriteAllText(Path.Combine(prepared, ".qwenpaw-pawport.json"), """{"state":"prepared"}""");
        Install();
        string intent = Directory.CreateDirectory(Path.Combine(Sources, ".plugin-intents")).FullName;
        string path = Path.Combine(intent, $"{Plugin}.json");
        File.WriteAllText(path, """{"schema":1,"intent":"uninstalled"}""");
        var scan = Catalog.Discover(Agent);
        Assert.Empty(scan.Plugins);
        Assert.Empty(scan.Issues);
        File.WriteAllText(path, "{}");
        Assert.Empty(Catalog.Discover(Agent).Plugins);
        Assert.Single(Catalog.Discover(Agent).Issues);
        File.Delete(path);
        Assert.Single(Catalog.Discover(Agent).Plugins);
    }

    [Fact]
    public async Task DuplicateIdsInvalidateRegisteredBindings()
    {
        var bound = await FixtureBindingAsync();
        Add("duplicate", """{"id":"DEMO-ONE","version":"1.0"}""");
        var scan = Catalog.Discover(Agent);
        Assert.Empty(scan.Plugins);
        Assert.Equal(2, scan.Issues.Count);
        Assert.Empty(await Catalog.BindToolsAsync(Chat, Ct));
        var response = await bound.Execute(Call(bound, "blocked"), Ct);
        Assert.True(response.IsError);
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData("../outside.dll")]
    [InlineData("D:/worker.dll")]
    [InlineData("/usr/bin/worker")]
    [InlineData("app\\worker.dll")]
    [InlineData("app//worker.dll")]
    [InlineData("missing.dll")]
    public void EntryMustBeAPresentCanonicalPackageMember(string entry)
    {
        Install();
        string manifest = Manifest().Replace("PluginFixtureWorker.dll", entry.Replace("\\", "\\\\"));
        File.WriteAllText(SourceFile("plugin.json"), manifest);
        var scan = Catalog.Discover(Agent);
        Assert.Empty(scan.Plugins);
        Assert.Single(scan.Issues);
    }

    [Theory]
    [InlineData("1.4.0", "2.0.0")]
    [InlineData("1.4.0", "1.5.0")]
    [InlineData("tools", "models")]
    [InlineData("PluginFixtureWorker.dll", "start.py")]
    [InlineData("qwenpaw-tools-v1", "unknown")]
    public void UnsupportedWorkersRemainInspectable(string from, string to)
    {
        Install();
        File.WriteAllText(SourceFile("plugin.json"), Manifest().Replace(from, to));
        var info = Catalog.Inspect(Agent, Plugin);
        Assert.False(info.Runnable);
        Assert.NotEmpty(info.Reason!);
        Assert.Throws<InvalidOperationException>(() => Catalog.Trust(Agent, Plugin, info.Revision));
    }

    [Theory]
    [InlineData("sample.echo", "execution.stop")]
    [InlineData("sample.echo", "rpc.private")]
    [InlineData("sample.echo", "sample..invalid")]
    [InlineData("alternate", "echo")]
    [InlineData("additionalProperties", "unsupportedKeyword")]
    [InlineData("\"timeout\":5", "\"timeout\":0")]
    public void InvalidToolDefinitionsFailClosed(string from, string to)
    {
        Install();
        File.WriteAllText(SourceFile("plugin.json"), Manifest().Replace(from, to));
        var scan = Catalog.Discover(Agent);
        Assert.Empty(scan.Plugins);
        Assert.Single(scan.Issues);
    }

    [Fact]
    public void RejectsLinkedSourcesAndMembers()
    {
        if (OperatingSystem.IsWindows())
            return;
        Install();
        Directory.CreateSymbolicLink(Path.Combine(Sources, "alias"), Source);
        File.CreateSymbolicLink(SourceFile("external"), Path.Combine(State, "outside"));
        Assert.Empty(Catalog.Discover(Agent).Plugins);
        Assert.Equal(2, Catalog.Discover(Agent).Issues.Count);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public void StateAndSourcesMustBeSeparateAndAgentKeysAreValidated()
    {
        Assert.Throws<ArgumentException>(() => new PluginCatalog(Sources, Source));
        Assert.Throws<ArgumentException>(() => Catalog.Discover("../outside"));
        Assert.Throws<ArgumentException>(() => Catalog.RevokeTrust(Agent, "../outside"));
    }
}
