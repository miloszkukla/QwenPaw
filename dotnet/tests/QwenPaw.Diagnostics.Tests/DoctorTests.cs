using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Storage;

namespace QwenPaw.Diagnostics.Tests;

public sealed partial class DoctorTests : IDisposable
{
    private const string Secret = "private-canary";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("paw-doctor-tests-");
    private string Root => Path.Combine(_temp.FullName, Secret + " # %25");
    private string History => Path.Combine(Root, "qwenpaw.db");

    public void Dispose() => _temp.Delete(true);

    private static ProviderProfile Provider(string id = "test-provider") =>
        new(id, Secret, ProviderKind.OpenAI, "https://example.invalid/" + Secret, "model-" + Secret);

    private PawHost Ready()
    {
        var host = new PawHost(Root);
        host.SaveProvider(Provider());
        host.SaveAgent(host.CurrentAgent with { ProviderId = Provider().Id, Name = Secret, Instructions = Secret });
        return host;
    }

    private static void Status(DoctorReport report, string code, DoctorStatus expected)
    {
        var actual = Assert.Single(report.Findings, f => f.Code == code);
        Assert.True(actual.Status == expected, $"Expected {code} to be {expected}.{Environment.NewLine}{report.Format()}");
        if (expected is DoctorStatus.Warning or DoctorStatus.Error)
            Assert.False(string.IsNullOrWhiteSpace(actual.Action));
    }

    private static void Redacted(DoctorReport report)
    {
        var rendered = report.Format();
        var serialized = JsonSerializer.Serialize(report);
        foreach (var value in new[] { Secret, "example.invalid", "SYNTHETIC_PROBE", "System.", "Exception", "paw-doctor-tests-" })
        {
            Assert.DoesNotContain(value, rendered, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(value, serialized, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Equal(report.Findings.Count, report.Passed + report.Skipped + report.Warnings + report.Errors);
        Assert.Equal(report.Errors == 0, report.Healthy);
    }

    // Include WAL and SHM bytes, directory timestamps and the existence of scheduler locks.
    private string[] Fingerprint() => Directory.EnumerateFileSystemEntries(Root, "*", SearchOption.AllDirectories)
        .Append(Root).Order(StringComparer.Ordinal).Select(path =>
        {
            var info = new FileInfo(path);
            string hash = "";
            if (info.Exists && !path.EndsWith(".lock", StringComparison.Ordinal))
            {
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                hash = Convert.ToHexString(SHA256.HashData(file));
            }
            return $"{path}|{File.GetLastWriteTimeUtc(path).Ticks}|{hash}";
        }).ToArray();

    [Fact]
    public async Task MissingProfileIsNotInitialized()
    {
        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Status(report, "profile.directory", DoctorStatus.Error);
        Assert.False(report.Healthy);
        Assert.Empty(_temp.EnumerateFileSystemInfos());
        Redacted(report);
    }

    [Fact]
    public async Task EmptyDirectoryDoesNotGainDatabaseSidecarsOrDefaults()
    {
        Directory.CreateDirectory(Root);
        var before = Fingerprint();

        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Status(report, "storage.history", DoctorStatus.Error);
        Status(report, "storage.inbox", DoctorStatus.Skipped);
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }

    [Fact]
    public async Task ClosedWalModeDatabaseStaysByteIdenticalWithoutSidecars()
    {
        await using (var host = Ready()) host.CreateChat("default", Secret);
        Assert.False(File.Exists(History + "-wal"));
        Assert.False(File.Exists(History + "-shm"));
        var before = Fingerprint();

        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Assert.Equal(before, Fingerprint());
        Status(report, "storage.history", DoctorStatus.Pass);
        Status(report, "storage.inbox", DoctorStatus.Pass);
        Status(report, "model.active", DoctorStatus.Pass);
        Status(report, "workspace.directory", DoctorStatus.Pass);
        Status(report, "workspace.persona", DoctorStatus.Pass);
        Status(report, "scroll.options", DoctorStatus.Pass);
        Assert.True(report.Healthy, report.Format());
        Redacted(report);
    }

    [Fact]
    public async Task BothOverloadsSeeCommittedWalDataWithoutChangingTheLiveProfile()
    {
        await using var host = Ready();
        var chat = host.CreateChat("default", Secret);
        host.Store.SetSetting("scroll-options:default", "{malformed-" + Secret);
        Assert.True(new FileInfo(History + "-wal").Length > 0);
        var before = Fingerprint();

        var live = await PawDoctor.InspectAsync(host, chatId: chat.Id, cancellationToken: Token);
        var direct = await PawDoctor.InspectAsync(Root, chatId: chat.Id, cancellationToken: Token);

        Assert.Equal(before, Fingerprint());
        Assert.Equal(live.Format(), direct.Format());
        Status(live, "storage.history", DoctorStatus.Pass);
        Status(live, "chat.scope", DoctorStatus.Pass);
        Status(live, "scroll.options", DoctorStatus.Error);
        Assert.False(live.Healthy);
        Redacted(live);
    }

    [Fact]
    public async Task BareStoreDoesNotAcquireWorkspaceOrScheduler()
    {
        using (var store = new PawStore(Root))
        {
            store.SaveProvider(Provider());
            store.SaveAgent(new("one", Secret, Secret, Provider().Id));
        }
        var before = Fingerprint();

        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Assert.Equal(before, Fingerprint());
        Status(report, "workspace.directory", DoctorStatus.Skipped);
        Status(report, "schedule.file", DoctorStatus.Skipped);
        Status(report, "storage.inbox", DoctorStatus.Skipped);
        Assert.True(report.Healthy, report.Format());
        Redacted(report);
    }

    [Fact]
    public async Task DamagedProfileAndMissingAgentsAreNeverRepaired()
    {
        Directory.CreateDirectory(Root);
        await File.WriteAllBytesAsync(History, new byte[4096], Token);
        var before = Fingerprint();
        var broken = await PawDoctor.InspectAsync(Root, cancellationToken: Token);
        Assert.Equal(before, Fingerprint());
        Status(broken, "storage.history", DoctorStatus.Error);

        File.Delete(History);
        using (new PawStore(Root)) { }
        before = Fingerprint();
        var empty = await PawDoctor.InspectAsync(Root, cancellationToken: Token);
        Assert.Equal(before, Fingerprint());
        Status(empty, "agent.selection", DoctorStatus.Error);
        Redacted(broken);
        Redacted(empty);
    }

    [Fact]
    public async Task CancellationIsObservedBeforeAnyInspection()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            PawDoctor.InspectAsync(Root, cancellationToken: source.Token));
        Assert.Empty(_temp.EnumerateFileSystemInfos());
    }
}
