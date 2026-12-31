using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Plugins.Tests;

public abstract class PluginFixture : IDisposable
{
    private readonly DirectoryInfo sandbox = Directory.CreateTempSubdirectory("paw-plugin-test-");
    protected const string Agent = "agent-a";
    protected const string Plugin = "demo-one";

    protected PluginFixture()
    {
        Sources = sandbox.CreateSubdirectory("installed").FullName;
        State = Path.Combine(sandbox.FullName, "state");
        Source = Directory.CreateDirectory(Path.Combine(Sources, "sample")).FullName;
        Marker = Path.Combine(sandbox.FullName, "launch.log");
        Catalog = new PluginCatalog(Sources, State);
    }

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    protected string Sources { get; }
    protected string Source { get; }
    protected string State { get; }
    protected string Marker { get; }
    protected PluginCatalog Catalog { get; }
    protected static ChatSpec Chat => ChatSpec.Create(Agent, sessionId: "scope-a");

    protected string SourceFile(string name) => Path.Combine(Source, name);

    protected static string Manifest(string id = Plugin, int timeout = 5) => $$$"""
        {
          "id": "{{{id}}}",
          "name": {"en-US":"Demo", "zh-CN":"示例"},
          "version": "1.2.3",
          "description": "A test worker",
          "type": "tool",
          "entry": {"backend": "PluginFixtureWorker.dll"},
          "sdk": {"version":"1.4.0", "capabilities":["tools","config"], "secrets":["test_key"]},
          "meta": {"execution":"qwenpaw-tools-v1","tools":[
            {"name":"echo", "method":"sample.echo", "description":"Echo a message",
             "enabled":true, "timeout":{{{timeout}}},
             "input_schema":{"type":"object","properties":{
               "message":{"type":"string","minLength":1,"maxLength":256},
               "count":{"type":"integer","minimum":1,"maximum":5},
               "mode":{"type":"string","enum":["first","last"]},
               "flags":{"type":"array","items":{"type":"boolean"},"maxItems":2}
             },"required":["message"],"additionalProperties":false}},
            {"name":"alternate","description":"Second tool","input_schema":{"type":"object","properties":{},"additionalProperties":false}}
          ]}
        }
        """;

    protected void Install(int timeout = 5)
    {
        foreach (string file in new[]
        {
            "PluginFixtureWorker.dll", "PluginFixtureWorker.runtimeconfig.json", "PluginFixtureWorker.deps.json",
            "QwenPaw.Plugins.dll", "QwenPaw.Core.dll", "QwenPaw.Runtime.dll", "QwenPaw.Scroll.dll"
        })
            File.Copy(Path.Combine(AppContext.BaseDirectory, file), SourceFile(file));
        File.WriteAllText(SourceFile("fixture-marker"), Marker);
        File.WriteAllText(SourceFile("plugin.json"), Manifest(timeout: timeout));
    }

    protected static void Activate(PluginCatalog catalog, string agent = Agent, string plugin = Plugin)
    {
        var info = catalog.Inspect(agent, plugin);
        catalog.Trust(agent, plugin, info.Revision);
        catalog.SetEnabled(agent, plugin, true);
        catalog.SetToolEnabled(agent, plugin, "echo", true);
    }

    protected async Task<ToolBinding> FixtureBindingAsync(int timeout = 5)
    {
        Install(timeout);
        Activate(Catalog);
        return Assert.Single(await Catalog.BindToolsAsync(Chat, Ct));
    }

    protected static ToolCall Call(ToolBinding tool, string message) =>
        new("call-1", tool.Definition.Name, JsonSerializer.Serialize(new { message }));

    protected async Task WaitForToolAsync()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (!File.Exists(Marker) || !File.ReadAllText(Marker).Contains("started", StringComparison.Ordinal))
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
    }

    public void Dispose()
    {
        sandbox.Delete(recursive: true);
        GC.SuppressFinalize(this);
    }
}
