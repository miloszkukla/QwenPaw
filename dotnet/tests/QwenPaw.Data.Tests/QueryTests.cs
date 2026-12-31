namespace QwenPaw.Data.Tests;

public sealed class QueryTests : DataFixture
{
    [Theory]
    [InlineData("DROP TABLE records")]
    [InlineData("DELETE FROM records")]
    [InlineData("ATTACH DATABASE 'other.db' AS other")]
    [InlineData("PRAGMA database_list")]
    [InlineData("VACUUM")]
    [InlineData("EXPLAIN SELECT * FROM records")]
    [InlineData("SELECT * FROM records; DROP TABLE records")]
    [InlineData("SELECT * FROM records; SELECT * FROM records")]
    [InlineData("SELECT * FROM records;\0SELECT 1")]
    [InlineData("SELECT * FROM records WHERE value = ?")]
    [InlineData("WITH q AS (SELECT * FROM records) DELETE FROM records")]
    [InlineData("WITH q AS (SELECT * FROM records) UPDATE records SET value=1")]
    [InlineData("SELECT sql FROM sqlite_master")]
    [InlineData("SELECT name FROM sqlite_schema")]
    [InlineData("SELECT rowid FROM records")]
    [InlineData("SELECT _rowid_ FROM records")]
    [InlineData("SELECT * FROM pragma_database_list")]
    [InlineData("SELECT * FROM pragma_table_info('records')")]
    [InlineData("SELECT * FROM sqlite_dbpage")]
    [InlineData("SELECT sqlite_version() FROM records")]
    [InlineData("SELECT readfile('unapproved') FROM records")]
    [InlineData("SELECT load_extension('unapproved') FROM records")]
    [InlineData("SELECT randomblob(4) FROM records")]
    [InlineData("SELECT printf('%f',value) FROM records")]
    [InlineData("SELECT CAST(value AS BLOB) FROM records")]
    [InlineData("SELECT 1e999 FROM records")]
    [InlineData("SELECT product, product FROM records")]
    [InlineData("SELECT product AS title, day AS TITLE FROM records")]
    [InlineData("WITH RECURSIVE n(i) AS (SELECT value FROM records UNION ALL SELECT i+1 FROM n) SELECT i FROM n")]
    [InlineData("SELECT 123")]
    public async Task DeniedStatementsLeaveNoTraceAndDataUnchanged(string sql)
    {
        await SalesAsync();
        var error = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.QueryAsync("sales", sql));
        Assert.DoesNotContain("unapproved", error.ToString());
        Assert.DoesNotContain(Home, error.ToString());
        Assert.Empty(await Workspace.HistoryAsync("sales"));
        var result = await Workspace.QueryAsync("sales", "SELECT sum(value) FROM records");
        Assert.Equal(34, result.Rows[0][0].GetInt32());
    }

    [Fact]
    public async Task JoinsAndWindowFunctionsUseActualReadSetAndPreserveOrdering()
    {
        await SalesAsync();
        var result = await Workspace.QueryAsync("sales", """
            WITH daily AS (
                SELECT day, SUM(value) AS total FROM records GROUP BY day
            )
            SELECT day, total, SUM(total) OVER (ORDER BY day) AS running
            FROM daily ORDER BY day
            """);
        Assert.Equal([24, 34], result.Rows.Select(r => r[2].GetInt32()));
        Assert.Equal(["day", "value"], Assert.Single(result.Trace.Reads).Columns);
    }

    [Fact]
    public async Task ReportsTruncationOnlyWhenAdditionalRowsExist()
    {
        await SalesAsync();
        var first = await Workspace.QueryAsync("sales", "SELECT day FROM records ORDER BY day", 2);
        Assert.Equal(2, first.Rows.Length);
        Assert.True(first.Trace.Truncated);
        Assert.Equal(2, first.Trace.MaxRows);
        var all = await Workspace.QueryAsync("sales", "SELECT day FROM records ORDER BY day", 4);
        Assert.False(all.Trace.Truncated);
        Assert.Equal(4, all.Rows.Length);
        var empty = await Workspace.QueryAsync("sales", "SELECT day FROM records WHERE value < 0");
        Assert.False(empty.Trace.Truncated);
        Assert.Empty(empty.Rows);
        Assert.Equal(["day"], empty.Columns);
        Assert.Equal(3, (await Workspace.HistoryAsync("sales")).Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(501)]
    public async Task RejectsInvalidRowLimits(int limit)
    {
        await SalesAsync();
        var error = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.QueryAsync("sales", "SELECT * FROM records", limit));
        Assert.Equal(DataFailure.InvalidRequest, error.Failure);
        Assert.Empty(await Workspace.HistoryAsync("sales"));
    }

    [Fact]
    public async Task BoundedOutputTruncatesWideRowsAndRetainsWholeCells()
    {
        var field = new string('a', 8192);
        await File.WriteAllTextAsync(Source, "col\n" + string.Join('\n', Enumerable.Repeat(field, 80)));
        await Workspace.ImportCsvAsync("wide", Source);
        var rows = await Workspace.QueryAsync("wide", "SELECT col FROM records");
        Assert.True(rows.Trace.Truncated);
        Assert.InRange(rows.Rows.Length, 1, 79);
        Assert.All(rows.Rows, row => Assert.Equal(field, row[0].GetString()));
        Assert.True((await Workspace.ExportAsync("wide", rows.Id, DataFormat.Json)).Content.Length <= 256 * 1024);
    }

    [Fact]
    public async Task InterruptsAnExcessiveCrossJoinBeforeSavingAnyResult()
    {
        await File.WriteAllTextAsync(Source, "n\n" + string.Join('\n', Enumerable.Range(1, 5000)));
        await Workspace.ImportCsvAsync("many", Source);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var error = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.QueryAsync("many",
            "SELECT SUM(a.n*b.n) FROM records a CROSS JOIN records b", cancellationToken: stop.Token));
        Assert.Equal(DataFailure.Limit, error.Failure);
        Assert.Empty(await Workspace.HistoryAsync("many"));
        Assert.Equal(5000, (await Workspace.QueryAsync("many", "SELECT count(*) FROM records")).Rows[0][0].GetInt32());
    }

    [Fact]
    public async Task CancellationWhileWaitingForWorkspaceLockLeavesItUsable()
    {
        await SalesAsync();
        var leasePath = Directory.GetFiles(Store, "workspace.lock", SearchOption.AllDirectories).Single();
        using (var locked = File.Open(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Workspace.QueryAsync("sales",
                "SELECT day FROM records", cancellationToken: timeout.Token));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Workspace.RemoveAsync("sales", timeout.Token));
        }
        Assert.Empty(await Workspace.HistoryAsync("sales"));
        Assert.Equal("sales", (await Workspace.DescribeAsync("sales")).Id);
    }
}