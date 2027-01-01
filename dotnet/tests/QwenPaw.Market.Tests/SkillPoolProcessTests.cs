using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Market.Tests;

public sealed class SkillPoolProcessTests : SkillPoolFixture
{
    private const string Parent = "QWENPAW_TEST_POOL_FOLDER";
    private const string Id = "QWENPAW_TEST_POOL_AGENT";
    private const string Expected = "QWENPAW_TEST_POOL_FINGERPRINT";
    private const string Draft = "QWENPAW_TEST_POOL_BUILTIN";

    [Fact]
    public async Task PackagedReviewSurvivesProcessExitAndSyncChecksTheSameFingerprint()
    {
        if (Environment.GetEnvironmentVariable(Parent) is { } folder)
        {
            Assert.StartsWith("paw-market-", folder);
            Assert.All(folder, c => Assert.True(char.IsAsciiLetterOrDigit(c) || c == '-'));
            var id = Guid.ParseExact(Environment.GetEnvironmentVariable(Id)!, "N").ToString("N");
            var directory = Path.Combine(Path.GetTempPath(), folder, "profile");
            var path = Path.Combine(directory, "workspaces", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id))));
            Assert.True(Directory.Exists(path));
            var reopened = new SkillPool(directory);
            var source = reopened.Inspect("builtin-en-make_plan");
            var update = reopened.PreviewBuiltIn("make_plan", "en", source.Revision);
            Assert.Equal(Environment.GetEnvironmentVariable(Draft), update.Fingerprint);
            Assert.Equal(source.Revision, update.Revision);
            var sync = reopened.PreviewSync(source, [new SkillPoolTarget(id, new WorkspaceService(path))], Ct);
            Assert.Equal(Environment.GetEnvironmentVariable(Expected), sync.Fingerprint);
            Assert.Equal(SkillPoolStatus.Installed, Assert.Single(reopened.Sync(sync, Ct)).Status);
            return;
        }

        var saved = Pool.Save(Pool.PreviewBuiltIn("make_plan"));
        var pending = Pool.PreviewBuiltIn("make_plan", "en", saved.Revision);
        var target = Agent(Guid.NewGuid().ToString("N"));
        var inspected = Pool.Inspect(saved.Name);
        var review = Pool.PreviewSync(inspected, [target], Ct);
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..",
            OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new ProcessStartInfo(File.Exists(dotnet) ? dotnet : "dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add("vstest");
        start.ArgumentList.Add(typeof(SkillPoolProcessTests).Assembly.Location);
        start.ArgumentList.Add($"--Tests:{typeof(SkillPoolProcessTests).FullName}.{nameof(PackagedReviewSurvivesProcessExitAndSyncChecksTheSameFingerprint)}");
        start.Environment[Parent] = new DirectoryInfo(Profile).Parent!.Name;
        start.Environment[Id] = target.AgentId;
        start.Environment[Expected] = review.Fingerprint;
        start.Environment[Draft] = pending.Fingerprint;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(90));
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start child test.");
        var stdout = process.StandardOutput.ReadToEndAsync(limit.Token);
        var stderr = process.StandardError.ReadToEndAsync(limit.Token);
        try { await process.WaitForExitAsync(limit.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await stdout + await stderr);
        Assert.Equal(inspected.Markdown, target.Workspace.ReadSkill(saved.Name));
        Assert.False(Installed(target, saved.Name).Enabled);
        Assert.Equal(inspected.Fingerprint, Pool.Inspect(saved.Name).Fingerprint);
        Assert.Equal(SkillPoolStatus.Stale, Assert.Single(Pool.Sync(review, Ct)).Status);
    }
}
