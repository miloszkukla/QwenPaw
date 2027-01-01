using QwenPaw.Core;
using Xunit;

namespace QwenPaw.Storage.Tests;

public sealed class DisabledToolTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-tool-edit-");
    private readonly PawStore _first;
    private readonly PawStore _second;
    private readonly AgentProfile _initial = new("local", "My agent", "private instructions", "p");

    public DisabledToolTests()
    {
        _first = new(_root.FullName);
        _first.SaveProvider(new("p", "Offline", ProviderKind.OpenAI, "https://offline.invalid", "small"));
        _first.SaveAgent(_initial);
        _second = new(_root.FullName);
    }

    [Fact]
    public void ChangesUseTheLatestProfileAndRejectStaleConcurrentLists()
    {
        _second.SaveAgent(_initial with { Name = "Renamed", MaxSteps = 21, ToolsEnabled = false, DisabledTools = [] });
        var ids = new[] { "other_extension", "read_file" };
        var changed = _first.UpdateDisabledTools(_initial, ids);
        ids[0] = "changed";
        Assert.Equal(["other_extension", "read_file"], changed.DisabledTools!);
        Assert.Equal("Renamed", changed.Name);
        Assert.Equal(21, changed.MaxSteps);
        Assert.False(changed.ToolsEnabled);
        Assert.Throws<InvalidOperationException>(() => _second.UpdateDisabledTools(_initial, ["edit_file"]));
        Assert.Throws<InvalidOperationException>(() => _second.UpdateDisabledTools(
            changed with { DisabledTools = ["read_file", "other_extension"] }, []));
        Assert.Equal(["other_extension", "read_file"], _second.GetAgent(_initial.Id)!.DisabledTools!);
        Assert.Empty(_second.UpdateDisabledTools(changed, []).DisabledTools!);
    }

    [Fact]
    public void AgentIdentityIsExactAndAMissingAgentIsNeverRecreated()
    {
        Assert.Throws<InvalidOperationException>(() =>
            _first.UpdateDisabledTools(_initial with { Id = "LOCAL" }, ["read_file"]));
        _second.DeleteAgent(_initial.Id);
        Assert.Throws<InvalidOperationException>(() => _first.UpdateDisabledTools(_initial, ["read_file"]));
        Assert.Null(_second.GetAgent(_initial.Id));
    }

    public void Dispose()
    {
        _second.Dispose();
        _first.Dispose();
        _root.Delete(true);
    }
}
