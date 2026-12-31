using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QwenPaw.Data.Tests;

public sealed class IntegrityTests : DataFixture
{
    [Fact]
    public async Task ValidatesBothSnapshotsAndSavedQueriesWithoutWritingFiles()
    {
        await SalesAsync();
        BuildDatabase();
        await Workspace.ImportSqliteAsync("shop", Database, ["orders", "regions"]);
        await Workspace.QueryAsync("sales", "SELECT COUNT(*) FROM records");
        await Workspace.QueryAsync("shop", "SELECT r.label, o.price FROM orders o JOIN regions r ON r.id=o.region");
        File.Delete(Directory.GetFiles(Store, "workspace.lock", SearchOption.AllDirectories).Single());
        var before = Directory.GetFiles(Store, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.GetLastWriteTimeUtc);
        await Workspace.ValidateAsync("sales");
        await Workspace.ValidateAsync("shop");
        var after = Directory.GetFiles(Store, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.GetLastWriteTimeUtc);
        Assert.Equal(before, after);
    }

    [Theory]
    [InlineData("schema.qpd", "count")]
    [InlineData("schema.qpd", "type")]
    [InlineData("schema.qpd", "hash")]
    [InlineData("schema.qpd", "owner")]
    [InlineData("schema.qpd", "relationship")]
    [InlineData("*.qpr", "extra")]
    [InlineData("*.qpr", "reads")]
    [InlineData("*.qpr", "rows")]
    public async Task RejectsInconsistentArchiveRecordsEvenWithAValidFileChecksum(string pattern, string mode)
    {
        BuildDatabase();
        await Workspace.ImportSqliteAsync("shop", Database, ["orders", "regions"]);
        await Workspace.QueryAsync("shop", "SELECT price FROM orders");
        string path = Directory.GetFiles(Store, pattern, SearchOption.AllDirectories).Single();
        var original = await File.ReadAllBytesAsync(path);
        var record = JsonNode.Parse(original.AsSpan(32))!;
        switch (mode)
        {
            case "count": record["info"]!["tables"]![0]!["rowCount"] = 84; break;
            case "type": record["info"]!["tables"]![0]!["columns"]![0]!["type"] = "TEXT"; break;
            case "hash": record["imageHash"] = new string('0', 64); break;
            case "owner": record["agentId"] = "other"; break;
            case "relationship": record["info"]!["relationships"]![0]!["referencedTable"] = "unselected"; break;
            case "extra": record["extra"] = "unexpected"; break;
            case "reads": record["trace"]!["reads"]![0]!["table"] = "other"; break;
            case "rows": record["rows"]![0]![0] = new JsonArray(42); break;
        }
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(record);
        await File.WriteAllBytesAsync(path, SHA256.HashData(body).Concat(body).ToArray());
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ValidateAsync("shop"));
    }

    [Fact]
    public async Task MissingSnapshotDoesNotCreateStorage()
    {
        await Assert.ThrowsAsync<DataAnalysisException>(() => Workspace.ValidateAsync("missing"));
        Assert.False(Directory.Exists(Store));
    }
}