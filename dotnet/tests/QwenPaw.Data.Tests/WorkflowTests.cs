namespace QwenPaw.Data.Tests;

public sealed class WorkflowTests : DataFixture
{
    [Fact]
    public async Task DailyMetricHasSavedReproducibleEvidenceAfterSourceRemoval()
    {
        var info = await SalesAsync();
        Assert.Equal(4, Assert.Single(info.Tables).RowCount);
        File.Delete(Source);
        string sql = "SELECT day, SUM(value) AS total FROM records WHERE product = 'X' AND day >= '2026-03-01' AND day < '2026-04-01' GROUP BY day ORDER BY day;";
        var answer = await Workspace.QueryAsync(info.Id, sql);
        Assert.Equal(["day", "total"], answer.Columns);
        Assert.Equal(2, answer.Rows.Length);
        Assert.Equal("2026-03-01", answer.Rows[0][0].GetString());
        Assert.Equal(18, answer.Rows[0][1].GetInt32());
        Assert.Equal(10, answer.Rows[1][1].GetInt32());
        Assert.Equal(info.SourceSha256, answer.Trace.SourceSha256);
        Assert.Equal(info.Revision, answer.Trace.Revision);
        Assert.Equal(["day", "product", "value"], Assert.Single(answer.Trace.Reads).Columns);
        var reopened = new DataWorkspace(Store, "analyst");
        var trace = Assert.Single(await reopened.HistoryAsync(info.Id));
        Assert.Equal(sql, trace.Sql);
        Assert.Equal(answer.Id, trace.Id);
        var restored = await reopened.GetResultAsync(info.Id, trace.Id);
        Assert.Equal(18, restored.Rows[0][1].GetInt32());
        Assert.Equal("sales", Assert.Single(await reopened.ListAsync()).Id);
        await Workspace.RemoveAsync(info.Id);
        Assert.Empty(await reopened.ListAsync());
    }

    [Fact]
    public async Task SelectedSqliteTablesHaveOnlyTheirOwnRecordsAndForeignKeys()
    {
        BuildDatabase();
        Assert.Equal(["hidden", "orders", "regions"], await Workspace.ListTablesAsync(Database));
        var info = await Workspace.ImportSqliteAsync("shop", Database, ["orders", "regions"]);
        var relation = Assert.Single(info.Relationships);
        Assert.Equal("orders", relation.Table);
        Assert.Equal(["region"], relation.Columns);
        Assert.Equal("regions", relation.ReferencedTable);
        Assert.Equal(["id"], relation.ReferencedColumns);
        File.Delete(Database);
        var answer = await Workspace.QueryAsync(info.Id, """
            SELECT r.label, sum(o.price) AS revenue FROM orders o
            JOIN regions r ON r.id=o.region GROUP BY r.label ORDER BY revenue DESC
            """);
        Assert.Equal("West", answer.Rows[0][0].GetString());
        Assert.Equal(12.5, answer.Rows[0][1].GetDouble());
        Assert.Equal(10, answer.Rows[1][1].GetDouble());
        Assert.Equal(["orders", "regions"], answer.Trace.Reads.Select(read => read.Table));
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.QueryAsync(info.Id, "SELECT * FROM hidden"));
    }

    [Fact]
    public async Task CountWithoutExplicitColumnsTracksItsTable()
    {
        await SalesAsync();
        var result = await Workspace.QueryAsync("sales", "SELECT COUNT(*) AS n FROM records");
        Assert.Equal(4, result.Rows[0][0].GetInt32());
        Assert.Equal("records", Assert.Single(result.Trace.Reads).Table);
    }
}