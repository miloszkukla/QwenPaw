namespace QwenPaw.Data.Tests;

public sealed class StorageTests : DataFixture
{
    [Theory]
    [InlineData("")]
    [InlineData("../other")]
    [InlineData(".")]
    [InlineData("...")]
    [InlineData("A/b")]
    [InlineData("A\\b")]
    [InlineData("name with spaces")]
    [InlineData("https://example.invalid")]
    [InlineData("file:///other.db")]
    public async Task StrictAgentAndDatasetIdsCannotSelectAPath(string id)
    {
        Assert.Throws<DataAnalysisException>(() => new DataWorkspace(Store, id));
        await SalesAsync();
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ImportCsvAsync(id, Source));
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.DescribeAsync(id));
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.GetResultAsync("sales", id));
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.RemoveAsync(id));
        Assert.Single(await Workspace.ListAsync());
    }

    [Fact]
    public async Task SameNamesRemainIsolatedAcrossAgentsAndResults()
    {
        var sales = await SalesAsync();
        var result = await Workspace.QueryAsync(sales.Id, "SELECT product FROM records");
        var other = new DataWorkspace(Store, "Other");
        Assert.Empty(await other.ListAsync());
        await File.WriteAllTextAsync(Source, "name\nother agent");
        var different = await other.ImportCsvAsync(sales.Id, Source);
        Assert.NotEqual(sales.Revision, different.Revision);
        await Assert.ThrowsAsync<DataAnalysisException>(() => other.GetResultAsync(sales.Id, result.Id));
        await Assert.ThrowsAsync<DataAnalysisException>(() => other.ExportAsync(sales.Id, result.Id, DataFormat.Csv));
        Assert.Empty(await other.HistoryAsync(sales.Id));
        var answer = await other.QueryAsync(sales.Id, "SELECT name FROM records");
        Assert.Equal("other agent", answer.Rows[0][0].GetString());
        await other.RemoveAsync(sales.Id);
        Assert.Equal(sales.Revision, (await Workspace.DescribeAsync(sales.Id)).Revision);
        Assert.Equal(result.Id, (await Workspace.GetResultAsync(sales.Id, result.Id)).Id);
    }

    [Fact]
    public async Task OverwritingAnExistingDatasetRequiresExplicitRemoval()
    {
        var original = await SalesAsync();
        await File.WriteAllTextAsync(Source, "replacement\nprivate");
        var error = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ImportCsvAsync(original.Id, Source));
        Assert.Equal(DataFailure.Conflict, error.Failure);
        Assert.Equal(original.SourceSha256, (await Workspace.DescribeAsync(original.Id)).SourceSha256);
        await Workspace.RemoveAsync(original.Id);
        var replacement = await Workspace.ImportCsvAsync(original.Id, Source);
        Assert.NotEqual(original.SourceSha256, replacement.SourceSha256);
    }

    [Theory]
    [InlineData("source")]
    [InlineData("parent")]
    [InlineData("private")]
    [InlineData("missing")]
    [InlineData("journal")]
    [InlineData("directory")]
    [InlineData("wrong-extension")]
    [InlineData("uri")]
    [InlineData("network")]
    public async Task SourcePathsFailClosedWithoutExposingLocalNames(string mode)
    {
        if (OperatingSystem.IsWindows() && mode is "source" or "parent")
            return;
        string path = Source;
        switch (mode)
        {
            case "source":
                string other = Path.Combine(Home, "private.csv");
                await File.WriteAllTextAsync(other, "x\nprivate");
                File.CreateSymbolicLink(Source, other);
                break;
            case "parent":
                await File.WriteAllTextAsync(Source, "x\nprivate");
                string link = Path.Combine(Home, "linked");
                Directory.CreateSymbolicLink(link, Home);
                path = Path.Combine(link, "source.csv");
                break;
            case "private":
                await Workspace.ListAsync();
                path = Path.Combine(Store, "private.csv");
                await File.WriteAllTextAsync(path, "x\nprivate");
                break;
            case "journal":
                BuildDatabase();
                await File.WriteAllBytesAsync(Database + "-journal", []);
                var error = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ListTablesAsync(Database));
                Assert.Equal(DataFailure.UnsafeSource, error.Failure);
                return;
            case "directory": Directory.CreateDirectory(Source); break;
            case "wrong-extension":
                path = Path.Combine(Home, "source.sqlite");
                await File.WriteAllTextAsync(path, "x\nprivate");
                break;
            case "uri": path = "file:///source.csv"; break;
            case "network": path = @"\\host.invalid\share\source.csv"; break;
        }
        var failure = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ImportCsvAsync("sales", path));
        Assert.Equal(DataFailure.UnsafeSource, failure.Failure);
        Assert.DoesNotContain(Home, failure.ToString());
        Assert.Empty(await Workspace.ListAsync());
    }

    [Theory]
    [InlineData("schema.qpd")]
    [InlineData("tables.qpd")]
    [InlineData("*.qpr")]
    public async Task CorruptRecordsAreNeverConsumedOrOverwritten(string pattern)
    {
        await SalesAsync();
        var previous = await Workspace.QueryAsync("sales", "SELECT * FROM records");
        var file = Directory.GetFiles(Store, pattern, SearchOption.AllDirectories).Single();
        byte[] content = await File.ReadAllBytesAsync(file);
        content[^1] ^= 1;
        await File.WriteAllBytesAsync(file, content);
        Task Read() => pattern switch
        {
            "schema.qpd" => Workspace.DescribeAsync("sales"),
            "tables.qpd" => Workspace.QueryAsync("sales", "SELECT * FROM records"),
            _ => Workspace.GetResultAsync("sales", previous.Id)
        };
        var error = await Assert.ThrowsAsync<DataAnalysisException>(Read);
        Assert.Equal(DataFailure.Storage, error.Failure);
        Assert.Equal(content, await File.ReadAllBytesAsync(file));
    }

    [Theory]
    [InlineData("schema.qpd")]
    [InlineData("tables.qpd")]
    [InlineData("workspace.lock")]
    [InlineData("*.qpr")]
    public async Task ReplacedStoreLinksAreNeverFollowedOrRemoved(string pattern)
    {
        if (OperatingSystem.IsWindows())
            return;
        await SalesAsync();
        var previous = await Workspace.QueryAsync("sales", "SELECT * FROM records");
        var file = Directory.GetFiles(Store, pattern, SearchOption.AllDirectories).Single();
        string outside = Path.Combine(Home, "outside.qpd");
        File.Move(file, outside);
        File.CreateSymbolicLink(file, outside);
        Task Read() => pattern == "*.qpr" ? Workspace.GetResultAsync("sales", previous.Id)
            : Workspace.QueryAsync("sales", "SELECT * FROM records");
        var error = await Assert.ThrowsAsync<DataAnalysisException>(Read);
        Assert.Equal(DataFailure.UnsafeSource, error.Failure);
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.RemoveAsync("sales"));
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public async Task AutomaticResultRetentionIsBoundedAndNeverDropsTheLatest()
    {
        await SalesAsync();
        var ids = new List<string>();
        for (int i = 0; i < 67; i++)
            ids.Add((await Workspace.QueryAsync("sales", "SELECT COUNT(*) FROM records")).Id);
        var history = await Workspace.HistoryAsync("sales");
        Assert.Equal(64, history.Count);
        Assert.Equal(ids[^1], history[0].Id);
        Assert.Equal(64, Directory.GetFiles(Store, "*.qpr", SearchOption.AllDirectories).Length);
        Assert.Equal(ids[^1], (await Workspace.GetResultAsync("sales", ids[^1])).Id);
    }

    [Fact]
    public async Task UnixStoreRejectsWritableRootsAndExposedSnapshots()
    {
        if (OperatingSystem.IsWindows())
            return;
        await SalesAsync();
        var original = File.GetUnixFileMode(Store);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, original);
        File.SetUnixFileMode(Store, original | UnixFileMode.GroupWrite);
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ListAsync());
        File.SetUnixFileMode(Store, original);
        var file = Directory.GetFiles(Store, "tables.qpd", SearchOption.AllDirectories).Single();
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        File.SetUnixFileMode(file, File.GetUnixFileMode(file) | UnixFileMode.OtherRead);
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.QueryAsync("sales", "SELECT * FROM records"));
    }

    [Fact]
    public async Task UnrelatedStorageFilesPreventDestructiveRemoval()
    {
        await SalesAsync();
        string folder = Path.GetDirectoryName(Directory.GetFiles(Store, "schema.qpd", SearchOption.AllDirectories).Single())!;
        string marker = Path.Combine(folder, "preserve.md");
        await File.WriteAllTextAsync(marker, "preserve");
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.RemoveAsync("sales"));
        Assert.Equal("preserve", await File.ReadAllTextAsync(marker));
        Assert.Equal("sales", Assert.Single(await Workspace.ListAsync()).Id);
    }
}