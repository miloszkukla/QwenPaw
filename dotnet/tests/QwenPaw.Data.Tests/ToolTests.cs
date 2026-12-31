using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Data.Tests;

public sealed class ToolTests : DataFixture
{
    private static Task<ChatMessage> Call(IReadOnlyList<ToolBinding> tools, string name, object args,
        CancellationToken token = default) =>
        tools.Single(t => t.Definition.Name == name).Execute(new ToolCall("turn", name, JsonSerializer.Serialize(args)), token);

    [Fact]
    public async Task DisabledByDefaultAndEveryToolRequiresApprovalForTheSelectedAgent()
    {
        Assert.Empty(DataTools.Create(Workspace));
        Assert.Empty(DataTools.Create(Workspace, []));
        Assert.False(Directory.Exists(Store));
        await SalesAsync();
        await SalesAsync("private");
        var selected = new[] { "sales" };
        var tools = DataTools.Create(Workspace, selected);
        selected[0] = "private";
        Assert.Equal(7, tools.Count);
        Assert.All(tools, binding =>
        {
            Assert.True(binding.Definition.RequiresApproval);
            var definition = JsonElement.Parse(binding.Definition.Schema);
            Assert.False(definition.GetProperty("additionalProperties").GetBoolean());
            Assert.DoesNotContain("private", binding.Definition.Schema);
            Assert.DoesNotContain(Home, binding.Definition.Schema);
        });
        var list = await Call(tools, "data_list", new { });
        Assert.False(list.IsError);
        Assert.Contains("sales", list.Text);
        Assert.DoesNotContain("private", list.Text);
        var schema = await Call(tools, "data_schema", new { dataset = "sales", table = "records" });
        Assert.False(schema.IsError);
        Assert.Contains("Values in USD", schema.Text);
        Assert.DoesNotContain(Home, schema.Text);
        Assert.True((await Call(tools, "data_schema", new { dataset = "private" })).IsError);
        Assert.True((await Call(tools, "data_query", new { dataset = "private", sql = "SELECT * FROM records" })).IsError);
        Assert.Empty(await Workspace.HistoryAsync("private"));
    }

    [Fact]
    public async Task PersistedGrantsRequireExactRevisionsForEverySelectedIdAtBindTime()
    {
        var old = await SalesAsync();
        var second = await SalesAsync("another");
        var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [old.Id] = old.Revision };
        var incomplete = Assert.Throws<DataAnalysisException>(() =>
            DataTools.Create(Workspace, [old.Id, second.Id], expectedRevisions: expected));
        Assert.Equal(DataFailure.Conflict, incomplete.Failure);
        expected[second.Id] = second.Revision;
        Assert.Equal(7, DataTools.Create(Workspace, [old.Id, second.Id], expectedRevisions: expected).Count);
        var selected = DataTools.Create(Workspace, [old.Id], expectedRevisions: expected);
        Assert.True((await Call(selected, "data_schema", new { dataset = second.Id })).IsError);
        await Workspace.RemoveAsync(old.Id);
        var missing = Assert.Throws<DataAnalysisException>(() =>
            DataTools.Create(Workspace, [old.Id], expectedRevisions: expected));
        Assert.Equal(DataFailure.Missing, missing.Failure);
        var current = await SalesAsync();
        var stale = Assert.Throws<DataAnalysisException>(() =>
            DataTools.Create(Workspace, [old.Id], expectedRevisions: expected));
        Assert.Equal(DataFailure.Conflict, stale.Failure);
        expected.Clear();
        expected["SALES"] = current.Revision;
        var alias = Assert.Throws<DataAnalysisException>(() =>
            DataTools.Create(Workspace, [old.Id], expectedRevisions: expected));
        Assert.Equal(DataFailure.Conflict, alias.Failure);
    }

    [Fact]
    public async Task RemovingAndReimportingAnIdInvalidatesExistingToolBindings()
    {
        var before = await SalesAsync();
        var tools = DataTools.Create(Workspace, [before.Id]);
        await Workspace.RemoveAsync(before.Id);
        var after = await SalesAsync();
        Assert.NotEqual(before.Revision, after.Revision);
        var stale = await Call(tools, "data_query", new { dataset = "sales", sql = "SELECT * FROM records" });
        Assert.True(stale.IsError);
        Assert.DoesNotContain("2026", stale.Text);
        Assert.Empty(await Workspace.HistoryAsync("sales"));
        var fresh = await Call(DataTools.Create(Workspace, ["sales"]), "data_query",
            new { dataset = "sales", sql = "SELECT * FROM records" });
        Assert.False(fresh.IsError);
    }

    [Fact]
    public async Task ToolRoundTripReturnsEvidencePagesAndArtifactsWithoutModelChosenPaths()
    {
        await SalesAsync();
        var delivered = new List<DataArtifact>();
        var tools = DataTools.Create(Workspace, ["sales"], (artifact, _) =>
        {
            delivered.Add(artifact);
            return Task.CompletedTask;
        });
        var answer = await Call(tools, "data_query", new
        {
            dataset = "sales", sql = "SELECT day, value FROM records ORDER BY value DESC", max_rows = 3
        });
        Assert.False(answer.IsError);
        Assert.Equal("turn", answer.ToolCallId);
        Assert.Equal("data_query", answer.ToolName);
        Assert.Equal(Role.Tool, answer.Role);
        var trace = JsonElement.Parse(answer.Text).GetProperty("trace");
        Assert.True(trace.GetProperty("truncated").GetBoolean());
        string id = trace.GetProperty("id").GetString()!;
        var history = await Call(tools, "data_history", new { dataset = "sales", limit = 1 });
        Assert.Contains(id, history.Text);
        var page = await Call(tools, "data_result", new { dataset = "sales", result = id, offset = 1, limit = 1 });
        var response = JsonElement.Parse(page.Text);
        Assert.Equal(2, response.GetProperty("nextOffset").GetInt32());
        Assert.Equal(10, response.GetProperty("rows")[0][1].GetInt32());
        var chart = await Call(tools, "data_chart", new { dataset = "sales", result = id, format = "line", x = "day", y = "value" });
        Assert.False(chart.IsError);
        var svg = Assert.Single(delivered);
        Assert.Equal("image/svg+xml", svg.MediaType);
        Assert.Contains(Convert.ToHexStringLower(SHA256.HashData(svg.Content)), chart.Text);
        Assert.True(JsonElement.Parse(chart.Text).GetProperty("delivered").GetBoolean());
        Assert.Null(chart.Attachments);
        Assert.DoesNotContain("<svg", chart.Text);
        var csv = await Call(tools, "data_export", new { dataset = "sales", result = id, format = "csv" });
        Assert.False(csv.IsError);
        Assert.Equal(2, delivered.Count);
        Assert.Contains("2026-03-01", Encoding.UTF8.GetString(delivered[1].Content));
        var bad = await Call(tools, "data_export", new { dataset = "sales", result = id, format = "json", path = Source });
        Assert.True(bad.IsError);
        Assert.Equal(2, delivered.Count);
        Assert.DoesNotContain(Home, bad.Text);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{\"dataset\":\"sales\",\"dataset\":\"sales\",\"sql\":\"SELECT * FROM records\"}")]
    [InlineData("{\"dataset\":\"sales\",\"path\":\"other\",\"sql\":\"SELECT * FROM records\"}")]
    [InlineData("{\"dataset\":\"sales\",\"sql\":false}")]
    [InlineData("{\"dataset\":\"sales\",\"sql\":\"SELECT * FROM records\",\"max_rows\":\"3\"}")]
    [InlineData("{\"dataset\":\"sales\",\"sql\":\"SELECT * FROM records\",\"max_rows\":-1}")]
    [InlineData("{\"dataset\":\"sales\",\"sql\":\"SELECT * FROM records\",\"max_rows\":10000}")]
    [InlineData("{\"dataset\":\"../sales\",\"sql\":\"SELECT * FROM records\"}")]
    public async Task InvalidToolCallsNeverRunQueries(string arguments)
    {
        await SalesAsync();
        var tool = DataTools.Create(Workspace, ["sales"]).Single(t => t.Definition.Name == "data_query");
        var result = await tool.Execute(new("turn", tool.Definition.Name, arguments), default);
        Assert.True(result.IsError);
        Assert.Empty(await Workspace.HistoryAsync("sales"));
        var wrong = await tool.Execute(new("turn", "data_export", arguments), default);
        Assert.True(wrong.IsError);
    }

    [Fact]
    public async Task DeliveryFailuresAndCancellationKeepOutputPrivate()
    {
        await SalesAsync();
        var answer = await Workspace.QueryAsync("sales", "SELECT * FROM records");
        var args = new { dataset = "sales", result = answer.Id, format = "csv" };
        var tools = DataTools.Create(Workspace, ["sales"], (_, _) => throw new IOException(Home));
        var failed = await Call(tools, "data_export", args);
        Assert.True(failed.IsError);
        Assert.DoesNotContain(Home, failed.Text);
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Call(tools, "data_export", args, stop.Token));
        var prepared = await Call(DataTools.Create(Workspace, ["sales"]), "data_export", args);
        Assert.False(JsonElement.Parse(prepared.Text).GetProperty("delivered").GetBoolean());
    }

    [Fact]
    public async Task VeryWideToolRowsReturnAHandleWithoutAnOversizedMessage()
    {
        await File.WriteAllTextAsync(Source, "a,b\n" + new string('a', 15000) + "," + new string('b', 15000));
        await Workspace.ImportCsvAsync("sales", Source);
        var result = await Call(DataTools.Create(Workspace, ["sales"]), "data_query",
            new { dataset = "sales", sql = "SELECT * FROM records" });
        Assert.False(result.IsError);
        Assert.True(result.Text.Length < 24000);
        Assert.Contains(Assert.Single(await Workspace.HistoryAsync("sales")).Id, result.Text);
    }
}