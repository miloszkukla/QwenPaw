using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

namespace QwenPaw.AgentImport.Tests;

public sealed class SourceTreeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-tree-");
    private readonly DirectoryInfo _home;
    private readonly ImportScan _scan;

    public SourceTreeTests()
    {
        _home = _root.CreateSubdirectory("home");
        _scan = new(new(ImportProvider.Codex, _home.FullName), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void OnlyExplicitLocalRootsAndSafeRelativePathsAreAccepted()
    {
        Assert.Throws<ArgumentException>(() => new ImportScan(new(ImportProvider.Codex, ""), default));
        Assert.Throws<ArgumentException>(() => new ImportScan(new(ImportProvider.Codex, "."), default));
        Assert.Throws<ArgumentException>(() => new ImportScan(new(ImportProvider.Codex, _home.FullName, _home.FullName), default));
        Assert.Throws<ArgumentException>(() => new ImportScan(new(ImportProvider.Qoder, "//network/home"), default));
        string external = Path.Combine(_root.FullName, "outside.md");
        File.WriteAllText(external, "Forbidden");
        Assert.Null(_scan.Home.Text("../outside.md"));
        Assert.Null(_scan.Home.Text(external));
        Assert.Null(_scan.Home.Text(@"..\outside.md"));
        Assert.Empty(_scan.Home.Files("..", ".md"));
        Assert.Null(new ImportScan(new(ImportProvider.Qoder, _home.FullName), default).UserData);
    }

    [Fact]
    public void FilesCannotEscapeViaLinksOrSpecialHandles()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return;
        string outside = Path.Combine(_root.FullName, "outside.md");
        File.WriteAllText(outside, "Forbidden");
        File.CreateSymbolicLink(Path.Combine(_home.FullName, "linked.md"), outside);
        Directory.CreateSymbolicLink(Path.Combine(_home.FullName, "sub"), _root.FullName);
        Assert.Throws<InvalidDataException>(() => new ImportScan(
            new(ImportProvider.Codex, Path.Combine(_home.FullName, "sub")), default));
        Assert.Null(_scan.Home.Text("linked.md"));
        Assert.Null(_scan.Home.Text("sub/outside.md"));
        Assert.Empty(_scan.Home.Files("", ".md", 8));
        Assert.Equal(0, MakeLink(outside, Path.Combine(_home.FullName, "copy.md")));
        Assert.Null(_scan.Home.Text("copy.md"));
        Assert.Equal(0, MakePipe(Path.Combine(_home.FullName, "pipe.md"), 384));
        Assert.Null(_scan.Home.Text("pipe.md"));
        Assert.NotEmpty(_scan.Warnings);
    }

    [Fact]
    public void OversizeFilesAndLinesCannotReturnTruncatedContent()
    {
        string file = Path.Combine(_home.FullName, "records.jsonl");
        File.WriteAllText(file, "{}\n" + new string('a', (4 << 20) + 1));
        Assert.Empty(_scan.Home.JsonLines("records.jsonl"));
        Assert.Null(_scan.Home.Text("records.jsonl", 8));
        using (var stream = File.Create(file)) stream.SetLength((64 << 20) + 1);
        Assert.Empty(_scan.Home.JsonLines("records.jsonl"));
        Assert.NotEmpty(_scan.Warnings);
    }

    [Fact]
    public void MalformedStringsAndDuplicatePropertiesAreExcluded()
    {
        string file = Path.Combine(_home.FullName, "records.jsonl");
        File.WriteAllText(file, "{\"a\":\"\\ud800\"}\n{\"a\":1,\"a\":2}\n{\"b\":42}\n");
        var record = Assert.Single(_scan.Home.JsonLines("records.jsonl"));
        Assert.Equal(42, record.GetProperty("b").GetInt32());
        Assert.NotEmpty(_scan.Warnings);
    }

    [Fact]
    public void ScanLimitsAreSharedByBothRoots()
    {
        var userData = _root.CreateSubdirectory("data");
        var scan = new ImportScan(new(ImportProvider.Qoder, _home.FullName, userData.FullName), default);
        File.WriteAllText(Path.Combine(_home.FullName, "first.md"), "ok");
        File.WriteAllText(Path.Combine(userData.FullName, "second.md"), "no");
        Assert.True(scan.Admit(bytes: (128 << 20) - 2));
        Assert.Equal("ok", scan.Home.Text("first.md"));
        Assert.Null(scan.UserData!.Text("second.md"));
        Assert.NotEmpty(scan.Warnings);
    }

    [Fact]
    public void OptionalIndexUsesPrivateReadOnlyCopyWithCommittedWalPages()
    {
        string file = Path.Combine(_home.FullName, "index.db");
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString());
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE items(value); INSERT INTO items VALUES (42)";
        command.ExecuteNonQuery();
        byte[] main = File.ReadAllBytes(file), wal = File.ReadAllBytes(file + "-wal");
        string? staged = null;
        long? number = null;
        _scan.Home.Database("index.db", copy =>
        {
            staged = copy.DataSource;
            using var read = copy.CreateCommand();
            read.CommandText = "SELECT value FROM items";
            number = (long?)read.ExecuteScalar();
            read.CommandText = "DELETE FROM items";
            Assert.Throws<SqliteException>(() => read.ExecuteNonQuery());
        });
        Assert.Equal(42L, number);
        Assert.NotEqual(file, staged);
        Assert.False(File.Exists(staged));
        Assert.Equal(main, File.ReadAllBytes(file));
        Assert.Equal(wal, File.ReadAllBytes(file + "-wal"));
    }

    [DllImport("libc", EntryPoint = "link")]
    private static extern int MakeLink(string source, string destination);

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakePipe(string path, int mode);

    [Fact]
    public void AnAncestorChangedToALinkAfterSelectionCannotRedirectReads()
    {
        if (OperatingSystem.IsWindows()) return;
        var parent = _home.CreateSubdirectory("parent");
        var child = parent.CreateSubdirectory("child");
        var scan = new ImportScan(new(ImportProvider.Codex, child.FullName), default);
        var other = _root.CreateSubdirectory("other").CreateSubdirectory("child");
        File.WriteAllText(Path.Combine(other.FullName, "copy.md"), "Outside the selected root");
        var path = parent.FullName;
        parent.MoveTo(Path.Combine(_home.FullName, "moved"));
        Directory.CreateSymbolicLink(path, other.Parent!.FullName);
        Assert.Null(scan.Home.Text("copy.md"));
    }

    public void Dispose()
    {
        _root.Delete(true);
        GC.SuppressFinalize(this);
    }
}
