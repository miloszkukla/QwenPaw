using Microsoft.Data.Sqlite;
using QwenPaw.Host;

namespace QwenPaw.Diagnostics.Tests;

public sealed partial class DoctorTests
{
    [Fact]
    public async Task ReadOnlyHistoryIsInspectedWithoutChangingPermissions()
    {
        if (OperatingSystem.IsWindows()) return;
        await using (var host = Ready()) { }
        var original = File.GetUnixFileMode(History);
        try
        {
            File.SetUnixFileMode(History, UnixFileMode.UserRead);
            var before = Fingerprint();
            var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

            Status(report, "storage.history", DoctorStatus.Pass);
            Status(report, "storage.history.permissions", DoctorStatus.Warning);
            Assert.Equal(UnixFileMode.UserRead, File.GetUnixFileMode(History));
            Assert.Equal(before, Fingerprint());
        }
        finally { File.SetUnixFileMode(History, original); }
    }

    [Fact]
    public async Task OrphanedWalWithoutShmIsReadOnlyAndIncludesCommittedChanges()
    {
        string live = Path.Combine(_temp.FullName, "live");
        Directory.CreateDirectory(Root);
        await using (var host = new PawHost(live))
        {
            host.Store.SetSetting("scroll-options:default", "{damaged-" + Secret);
            foreach (var name in new[] { "qwenpaw.db", "qwenpaw.db-wal" })
                File.Copy(Path.Combine(live, name), Path.Combine(Root, name));
        }
        var before = Fingerprint();
        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Status(report, "storage.history", DoctorStatus.Pass);
        Status(report, "scroll.options", DoctorStatus.Error);
        Assert.Equal(before, Fingerprint());
        Assert.False(File.Exists(History + "-shm"));
        Redacted(report);
    }

    [Theory]
    [InlineData("PRAGMA user_version=9")]
    [InlineData("PRAGMA application_id=1")]
    [InlineData("PRAGMA foreign_keys=OFF; DELETE FROM providers")]
    [InlineData("DROP TABLE settings")]
    [InlineData("DROP TABLE settings; CREATE VIEW settings AS SELECT id as key, payload as value FROM providers")]
    public async Task IncompatibleOrDamagedSchemaIsRejectedBeforeReadingSettings(string change)
    {
        await using (var host = Ready()) { }
        await using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = History,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWrite
        }.ToString()))
        {
            await connection.OpenAsync(Token);
            await using var command = connection.CreateCommand();
            command.CommandText = change;
            await command.ExecuteNonQueryAsync(Token);
        }
        var before = Fingerprint();
        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Status(report, "storage.history", DoctorStatus.Error);
        Status(report, "storage.inbox", DoctorStatus.Pass);
        Assert.DoesNotContain(report.Findings, f => f.Code == "agent.selection");
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }

    [Fact]
    public async Task CorruptInboxDoesNotSuppressCoreChecks()
    {
        await using (var host = Ready()) { }
        await File.WriteAllBytesAsync(Path.Combine(Root, "inbox.db"), new byte[1024], Token);
        var before = Fingerprint();
        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Status(report, "storage.inbox", DoctorStatus.Error);
        Status(report, "storage.history", DoctorStatus.Pass);
        Status(report, "model.active", DoctorStatus.Pass);
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }

    [Fact]
    public async Task ActiveRollbackJournalIsNeverRecoveredOrRemoved()
    {
        await using (var host = Ready()) { }
        await File.WriteAllBytesAsync(History + "-journal", [1, 2, 3], Token);
        var before = Fingerprint();
        var report = await PawDoctor.InspectAsync(Root, cancellationToken: Token);

        Status(report, "storage.history", DoctorStatus.Warning);
        Assert.DoesNotContain(report.Findings, f => f.Code == "agent.selection");
        Assert.Equal(before, Fingerprint());
        Redacted(report);
    }

    [Fact]
    public async Task MultipleConcurrentReadersLeaveOneLiveProfileUntouched()
    {
        await using var host = Ready();
        var before = Fingerprint();
        var reports = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => PawDoctor.InspectAsync(host, cancellationToken: Token)));

        Assert.All(reports, report =>
        {
            Status(report, "storage.history", DoctorStatus.Pass);
            Assert.Equal(reports[0].Format(), report.Format());
            Redacted(report);
        });
        Assert.Equal(before, Fingerprint());
    }
}
