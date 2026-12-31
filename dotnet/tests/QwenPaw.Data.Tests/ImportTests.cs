using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Data.Tests;

public sealed class ImportTests : DataFixture
{
    [Fact]
    public async Task QuotedUtf8CsvDistinguishesNullAndEmptyAndPreservesIds()
    {
        const string input = "\uFEFFid,\"quote\"\"column\",城市,amount,optional\r\n" +
            "001,\"said \"\"yes\"\", then\r\nleft\",上海,12.5,\r\n" +
            "002,done,北京,-3,\"\"\r\n";
        await File.WriteAllTextAsync(Source, input);
        var info = await Workspace.ImportCsvAsync("sales", Source);
        var table = Assert.Single(info.Tables);
        Assert.Equal("records", table.Name);
        Assert.Equal(["TEXT", "TEXT", "TEXT", "REAL", "TEXT"], table.Columns.Select(column => column.Type));
        Assert.True(table.Columns[^1].Nullable);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input))), info.SourceSha256);
        var result = await Workspace.QueryAsync(info.Id, "SELECT * FROM records ORDER BY id");
        Assert.Equal("quote\"column", result.Columns[1]);
        Assert.Equal("001", result.Rows[0][0].GetString());
        Assert.Equal("said \"yes\", then\r\nleft", result.Rows[0][1].GetString());
        Assert.Equal("上海", result.Rows[0][2].GetString());
        Assert.Equal(-3, result.Rows[1][3].GetDouble());
        Assert.Equal(JsonValueKind.Null, result.Rows[0][4].ValueKind);
        Assert.Equal("", result.Rows[1][4].GetString());
    }

    [Fact]
    public async Task LargeIdentifiersAreNeverRoundedByMixedNumericInference()
    {
        await File.WriteAllTextAsync(Source, "identifier,value\n9007199254740993,9007199254740993\n42,1.25");
        var info = await Workspace.ImportCsvAsync("sales", Source);
        var result = await Workspace.QueryAsync(info.Id, "SELECT * FROM records ORDER BY identifier DESC");
        Assert.Equal(9007199254740993L, result.Rows[0][0].GetInt64());
        Assert.Equal("9007199254740993", result.Rows[0][1].GetString());
    }

    [Theory]
    [InlineData("a,b\n1,2,3")]
    [InlineData("a,b\n1")]
    [InlineData("a,,b\n1,,3")]
    [InlineData("name,Name\n1,2")]
    [InlineData("a\n\"open")]
    [InlineData("a\nq\"r")]
    [InlineData("a\n\"closed\"extra")]
    [InlineData("a\nx\0y")]
    [InlineData(" a,b\n1,2")]
    [InlineData("a\n\"null\0\"")]
    public async Task MalformedRecordsNeverPublishAPartialDataset(string input)
    {
        await File.WriteAllTextAsync(Source, input);
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ImportCsvAsync("bad", Source));
        Assert.Empty(await Workspace.ListAsync());
    }

    [Theory]
    [InlineData("encoding")]
    [InlineData("field")]
    [InlineData("columns")]
    [InlineData("rows")]
    [InlineData("file")]
    public async Task InputLimitsAreCheckedBeforePublishing(string mode)
    {
        switch (mode)
        {
            case "encoding": await File.WriteAllBytesAsync(Source, [0xff, 0x80]); break;
            case "field": await File.WriteAllTextAsync(Source, "column\n" + new string('a', 17000)); break;
            case "columns": await File.WriteAllTextAsync(Source, string.Join(',', Enumerable.Range(1, 65))); break;
            case "rows": await File.WriteAllTextAsync(Source, "x\n" + string.Concat(Enumerable.Repeat("a\n", 100001))); break;
            default:
                using (var stream = File.Create(Source))
                    stream.SetLength(16 * 1024 * 1024 + 1);
                break;
        }
        var error = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ImportCsvAsync("bad", Source));
        Assert.Equal(mode == "encoding" ? DataFailure.Import : DataFailure.Limit, error.Failure);
        Assert.Empty(await Workspace.ListAsync());
    }

    [Fact]
    public async Task UnselectedTablesAndTheirNamesDoNotEnterTheSnapshot()
    {
        BuildDatabase();
        var info = await Workspace.ImportSqliteAsync("orders", Database, ["orders"]);
        Assert.Empty(info.Relationships);
        Assert.Equal("orders", Assert.Single(info.Tables).Name);
        foreach (var path in Directory.GetFiles(Store, "*.qpd", SearchOption.AllDirectories))
        {
            var bytes = await File.ReadAllBytesAsync(path);
            foreach (var value in new[] { "East", "West", "unselected-secret", "hidden", "regions", "not_copied", Home })
                Assert.Equal(-1, bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(value)));
        }
        var result = await Workspace.QueryAsync("orders", "SELECT sum(price) FROM orders");
        Assert.Equal(22.5, result.Rows[0][0].GetDouble());
    }

    [Fact]
    public async Task ExplicitCompositeForeignKeyAndEscapedNamesAreRetained()
    {
        BuildDatabase(""""
            CREATE TABLE "monthly ""report"""(area TEXT, month TEXT, PRIMARY KEY(area, month));
            CREATE TABLE "orders detail"(name TEXT, district TEXT, period TEXT,
               FOREIGN KEY(district,period) REFERENCES "monthly ""report"""(area,month));
            INSERT INTO "monthly ""report""" VALUES('west','March');
            INSERT INTO "orders detail" VALUES('one','west','March');
            """");
        var info = await Workspace.ImportSqliteAsync("sales", Database, ["monthly \"report\"", "orders detail"]);
        var link = Assert.Single(info.Relationships);
        Assert.Equal(["district", "period"], link.Columns);
        Assert.Equal(["area", "month"], link.ReferencedColumns);
        var answer = await Workspace.QueryAsync("sales", "SELECT name FROM \"orders detail\"");
        Assert.Equal("one", answer.Rows[0][0].GetString());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("unknown")]
    [InlineData("repeated")]
    [InlineData("view")]
    [InlineData("catalog")]
    [InlineData("malformed")]
    [InlineData("binary")]
    [InlineData("generated")]
    [InlineData("virtual")]
    [InlineData("wal")]
    [InlineData("journal")]
    [InlineData("shm")]
    [InlineData("header")]
    public async Task SqliteOnlyAcceptsApprovedOrdinaryTablesFromStandaloneFiles(string mode)
    {
        string[] names = ["orders"];
        if (mode == "malformed")
            await File.WriteAllTextAsync(Database, "not a database");
        else
            BuildDatabase(mode switch
            {
                "binary" => "CREATE TABLE orders(payload BLOB); INSERT INTO orders VALUES(x'0102');",
                "generated" => "CREATE TABLE orders(n INTEGER, derived INTEGER GENERATED ALWAYS AS (n + 1));",
                "virtual" => "CREATE VIRTUAL TABLE orders USING fts5(content);",
                _ => null
            });
        switch (mode)
        {
            case "none": names = []; break;
            case "unknown": names = ["unknown"]; break;
            case "repeated": names = ["orders", "orders"]; break;
            case "view": names = ["not_a_table"]; break;
            case "catalog": names = ["sqlite_master"]; break;
            case "wal" or "journal" or "shm": await File.WriteAllBytesAsync(Database + "-" + mode, []); break;
            case "header":
                var bytes = await File.ReadAllBytesAsync(Database);
                bytes[18] = bytes[19] = 2;
                await File.WriteAllBytesAsync(Database, bytes);
                break;
            case "virtual": Assert.Empty(await Workspace.ListTablesAsync(Database)); break;
        }
        var error = await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ImportSqliteAsync("shop", Database, names));
        Assert.DoesNotContain(Home, error.ToString());
        Assert.Empty(await Workspace.ListAsync());
    }
}