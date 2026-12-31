using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public sealed class MarketWriteTests : MarketFixture
{
    private const string ChildFolder = "QWENPAW_TEST_MARKET_FOLDER";

    [Fact]
    public void ManifestWriteFailureRestoresThePreviousHistoryAndProtectsInstalledBytes()
    {
        Market.Install(Market.PreviewMarkdown(Instructions("1")));
        var original = Market.Update(Market.PreviewMarkdown(Instructions("2")));
        string history = Assert.Single(Directory.GetFiles(Path.Combine(Workspace.Root, ".qwenpaw", "market-v1")));
        var priorHistory = File.ReadAllBytes(history);
        string manifest = Path.Combine(Workspace.Root, "skill.json");
        var state = JsonNode.Parse(File.ReadAllText(manifest))!;
        state["filler"] = "";
        state["filler"] = new string('x', 1024 * 1024 - Encoding.UTF8.GetByteCount(state.ToJsonString()) - 4);
        File.WriteAllText(manifest, state.ToJsonString());
        var priorManifest = File.ReadAllBytes(manifest);

        var review = Market.PreviewMarkdown(Instructions("3.0-rc-with-additional-version-data"));
        Assert.Throws<IOException>(() => Market.Update(review));
        Assert.Equal(priorManifest, File.ReadAllBytes(manifest));
        Assert.Equal(priorHistory, File.ReadAllBytes(history));
        Assert.Equal(original, Assert.Single(Market.ListInstalled(original.Name)));
        Assert.Equal(Instructions("2"), Workspace.ReadSkill(original.Name));
        Assert.Equal("1", Assert.Single(Market.History(original.Name)).Version);
    }

    [Fact]
    public async Task CompetingProcessesCanCommitOnlyOneReviewedUpdate()
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        if (Environment.GetEnvironmentVariable(ChildFolder) is { } name)
        {
            Assert.StartsWith("paw-market-", name);
            Assert.All(name, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-'));
            var root = Path.Combine(Path.GetTempPath(), name);
            var second = new SkillMarket(new WorkspaceService(Path.Combine(root, "agent")));
            var alternate = second.PreviewMarkdown(Instructions("3"));
            Signal(Path.Combine(root, "ready"));
            while (!File.Exists(Path.Combine(root, "go")))
                await Task.Delay(20, limit.Token);
            bool updated = TryUpdate(second, alternate);
            Signal(Path.Combine(root, updated ? "installed" : "stale"));
            return;
        }

        var first = Market.Install(Market.PreviewMarkdown(Instructions("1")));
        var next = Market.PreviewMarkdown(Instructions("2"));
        string host = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new ProcessStartInfo(File.Exists(host) ? host : "dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(MarketWriteTests).Assembly.Location);
        start.ArgumentList.Add($"--Tests:{typeof(MarketWriteTests).FullName}.{nameof(CompetingProcessesCanCommitOnlyOneReviewedUpdate)}");
        start.Environment[ChildFolder] = Directory.GetParent(Workspace.Root)!.Name;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start the test host.");
        var stdout = child.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = child.StandardError.ReadToEndAsync(limit.Token);
        bool applied;
        try
        {
            while (!File.Exists(LocalPath("ready")) && !child.HasExited)
                await Task.Delay(20, limit.Token);
            Signal(LocalPath("go"));
            applied = TryUpdate(Market, next);
            await child.WaitForExitAsync(limit.Token);
        }
        finally
        {
            if (!child.HasExited)
                child.Kill(entireProcessTree: true);
        }
        string output = await stdout + await stderr;
        Assert.True(child.ExitCode == 0, output);
        Assert.True(File.Exists(LocalPath("ready")), output);
        Assert.Equal(!applied, File.Exists(LocalPath("installed")));
        Assert.Equal(applied, File.Exists(LocalPath("stale")));
        Assert.Equal(applied ? "2" : "3", Assert.Single(Market.ListInstalled(first.Name)).Version);
        Assert.Equal(first.Revision, Assert.Single(Market.History(first.Name)).Revision);
    }

    private static void Signal(string path)
    {
        using var file = new FileStream(path, FileMode.CreateNew);
        file.WriteByte(1);
    }

    private static bool TryUpdate(SkillMarket host, SkillPreview preview)
    {
        try { host.Update(preview); return true; }
        catch (InvalidOperationException) { return false; }
    }
}
