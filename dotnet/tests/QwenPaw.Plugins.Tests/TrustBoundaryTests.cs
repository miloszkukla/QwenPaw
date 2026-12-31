using System.Diagnostics;
using System.Text;

namespace QwenPaw.Plugins.Tests;

public sealed class TrustBoundaryTests : PluginFixture
{
    public static bool Linux => OperatingSystem.IsLinux();

    [Fact]
    public void DirectoryInPlaceOfLifecycleMarkerFailsClosed()
    {
        Install();
        Directory.CreateDirectory(Path.Combine(Sources, ".plugin-intents", $"{Plugin}.json"));
        var result = Catalog.Discover(Agent);
        Assert.Empty(result.Plugins);
        Assert.Single(result.Issues);
    }

    [Fact]
    public void DamagedSettingsCannotAuthorizeAndCanBeRevoked()
    {
        Install();
        Activate(Catalog);
        string file = Assert.Single(Directory.GetFiles(State, "*.json", SearchOption.AllDirectories));
        File.WriteAllText(file, "{}");
        var result = Catalog.Discover(Agent);
        Assert.Empty(result.Plugins);
        Assert.Single(result.Issues);
        Catalog.RevokeTrust(Agent, Plugin);
        Assert.False(File.Exists(file));
        Assert.False(Catalog.Inspect(Agent, Plugin).Trusted);
    }

    [Fact]
    public async Task RechecksPackageContentsAfterResolvingPrivateSettings()
    {
        Install();
        var catalog = new PluginCatalog(Sources, State, (_, _, _, _) =>
        {
            File.WriteAllText(SourceFile("new-dependency.dat"), "Changed after the user's approval.");
            return ValueTask.FromResult<string?>("sensitive-example");
        });
        Activate(catalog);
        var binding = Assert.Single(await catalog.BindToolsAsync(Chat, Ct));
        var result = await binding.Execute(Call(binding, "blocked"), Ct);
        Assert.True(result.IsError);
        Assert.DoesNotContain("sensitive-example", result.Text);
        Assert.False(File.Exists(Marker));
        Assert.False(catalog.Inspect(Agent, Plugin).Trusted);
    }

    [Fact]
    public async Task MovingAReviewedPackageRequiresANewDecision()
    {
        var binding = await FixtureBindingAsync();
        string moved = Path.Combine(Sources, "moved");
        Directory.Move(Source, moved);
        var current = Catalog.Inspect(Agent, Plugin);
        Assert.False(current.Trusted);
        Assert.False(current.Enabled);
        Assert.True((await binding.Execute(Call(binding, "old"), Ct)).IsError);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task RejectsWorkerFromAnotherGeneration()
    {
        Install();
        byte[] body = """
            {"jsonrpc":"2.0","id":"deps","method":"execution.dependencies","params":{
              "identity":{"plugin_id":"demo-one","instance_id":"foreign","generation":1},"snapshot":{}}}
            """u8.ToArray();
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        File.WriteAllBytes(SourceFile("fixture-header"), [.. header, .. body]);
        Activate(Catalog);
        var binding = Assert.Single(await Catalog.BindToolsAsync(Chat, Ct));
        var result = await binding.Execute(Call(binding, "not sent"), Ct);
        Assert.True(result.IsError);
        Assert.Single(File.ReadAllLines(Marker));
    }

    [Theory(Skip = "Uses Linux filesystem utilities.", SkipUnless = nameof(Linux))]
    [InlineData("ln")]
    [InlineData("mkfifo")]
    public async Task RefusesHardLinkedAndNonregularPackageFiles(string operation)
    {
        Install();
        var info = new ProcessStartInfo(operation) { UseShellExecute = false };
        if (operation == "ln")
            info.ArgumentList.Add(SourceFile("plugin.json"));
        info.ArgumentList.Add(SourceFile("unsafe-item"));
        using var child = Process.Start(info)!;
        await child.WaitForExitAsync(Ct);
        Assert.Equal(0, child.ExitCode);
        var result = Catalog.Discover(Agent);
        Assert.Empty(result.Plugins);
        Assert.Single(result.Issues);
    }
}
