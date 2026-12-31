using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Plugins.Tests;

public sealed class WorkerTests : PluginFixture
{
    [Fact]
    public async Task ApprovedCallUsesNativeWorkerAndIsolatedCopy()
    {
        var binding = await FixtureBindingAsync();
        Assert.True(binding.Definition.RequiresApproval);
        Assert.True(binding.Definition.Name.Length <= 64);
        Assert.False(File.Exists(Marker));

        var reply = await binding.Execute(Call(binding, "你好 🌍"), Ct);
        Assert.False(reply.IsError, reply.Text);
        Assert.Equal("你好 🌍", reply.Text);
        Assert.Equal(Role.Tool, reply.Role);
        Assert.Equal("call-1", reply.ToolCallId);
        Assert.Equal(binding.Definition.Name, reply.ToolName);
        string[] record = Assert.Single(File.ReadAllLines(Marker)).Split('|');
        Assert.NotEqual(Environment.ProcessId, int.Parse(record[0]));
        Assert.NotEqual(Source, record[1]);
        Assert.False(Directory.Exists(record[1]));
        Assert.True(File.Exists(SourceFile("PluginFixtureWorker.dll")));
    }

    [Fact]
    public async Task WorkerReceivesOnlyItsApprovedScopeAndFreshGeneration()
    {
        var binding = await FixtureBindingAsync();
        async Task<JsonElement> Probe()
        {
            var reply = await binding.Execute(Call(binding, "probe"), Ct);
            Assert.False(reply.IsError, reply.Text);
            using var json = JsonDocument.Parse(reply.Text);
            return json.RootElement.Clone();
        }

        var first = await Probe();
        var second = await Probe();
        Assert.Equal(Plugin, first.GetProperty("PluginId").GetString());
        Assert.Equal(Agent, first.GetProperty("WorkspaceId").GetString());
        Assert.Equal("scope-a", first.GetProperty("SessionId").GetString());
        Assert.Equal("call-1", first.GetProperty("ToolCallId").GetString());
        Assert.Equal("sample.echo", first.GetProperty("Method").GetString());
        Assert.Equal("echo", first.GetProperty("Name").GetString());
        Assert.False(first.GetProperty("PrivateKey").GetBoolean());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("AmbientHome").ValueKind);
        Assert.Equal(JsonValueKind.Null, first.GetProperty("AmbientPath").ValueKind);
        Assert.NotEqual(first.GetProperty("InstanceId").GetString(), second.GetProperty("InstanceId").GetString());
        Assert.True(second.GetProperty("Generation").GetInt64() > first.GetProperty("Generation").GetInt64());
    }
}
