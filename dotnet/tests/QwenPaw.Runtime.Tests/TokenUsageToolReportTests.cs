using System.Text;
using System.Text.Json;

namespace QwenPaw.Runtime.Tests;

public sealed partial class TokenUsageToolTests
{
    [Fact]
    public async Task BoundedGroupsRetainFullTotalsDistinctRunsAndDeterministicOrdering()
    {
        var points = Enumerable.Range(0, 15).Reverse().Select(i =>
            new TokenUsagePoint(Today.AddDays(-i), $"provider-{i:00}", "shared", 10, 7, 2)).ToArray();
        // One run can report many models, dates and purposes.
        var value = Json(await AskAsync("""{"days":15}""",
            query: (_, _) => Task.FromResult(new TokenUsageReport(1, points))));
        Assert.Equal(1, Number(value, "runs"));
        Assert.Equal(255, Number(value, "total"));
        Assert.Equal(30, Number(value, "cached"));
        Assert.Equal(7, Number(value, "omitted_models"));
        Assert.Equal(8, Number(value, "omitted_dates"));
        Assert.Equal(Enumerable.Range(0, 8).Select(i => $"provider-{i:00}"),
            value.GetProperty("by_model").EnumerateArray().Select(p => p.GetProperty("provider_id").GetString()));
        Assert.Equal(Enumerable.Range(-6, 7).Select(Today.AddDays),
            value.GetProperty("by_date").EnumerateArray().Select(p => p.GetProperty("date").Deserialize<DateOnly>()));
    }

    [Fact]
    public async Task EvenFullyEscapedLabelsKeepOutputSmallAndCountersWide()
    {
        var points = Enumerable.Range(0, 200).Select(i =>
            new TokenUsagePoint(Today.AddDays(-i), new('张', 128), new string('界', 253) + $"{i:000}",
                int.MaxValue, int.MaxValue, int.MaxValue)).ToArray();
        var loop = await AskAsync("""{"days":365}""", query: (_, _) => Task.FromResult(new TokenUsageReport(200, points)));
        var value = Json(loop);
        Assert.Equal(400L * int.MaxValue, Number(value, "total"));
        Assert.Equal(200L * int.MaxValue, Number(value, "cached"));
        Assert.Equal(192, Number(value, "omitted_models"));
        Assert.Equal(193, Number(value, "omitted_dates"));
        Assert.True(Encoding.UTF8.GetByteCount(loop.Result.Text) < 24 * 1024);
    }

    [Theory]
    [InlineData("earlier")]
    [InlineData("later")]
    [InlineData("provider")]
    [InlineData("model")]
    [InlineData("bad-provider")]
    [InlineData("bad-model")]
    [InlineData("negative-input")]
    [InlineData("negative-output")]
    [InlineData("negative-cached")]
    [InlineData("input-overflow")]
    [InlineData("total-overflow")]
    [InlineData("empty-data")]
    [InlineData("zero-runs")]
    [InlineData("negative-runs")]
    [InlineData("oversized")]
    [InlineData("storage-error")]
    [InlineData("callback-timeout")]
    public async Task InvalidOrMismatchedHostReportsAreNeverReturnedToTheModel(string scenario)
    {
        var valid = new TokenUsagePoint(Today, "primary", "shared", 4, 3, 1);
        var point = scenario switch
        {
            "earlier" => valid with { Date = Today.AddDays(-1) },
            "later" => valid with { Date = Today.AddDays(1) },
            "provider" => valid with { ProviderId = Secret },
            "model" => valid with { ModelName = Secret },
            "bad-provider" => valid with { ProviderId = "bad\tlabel" },
            "bad-model" => valid with { ModelName = new('x', 257) },
            "negative-input" => valid with { InputTokens = -1 },
            "negative-output" => valid with { OutputTokens = -1 },
            "negative-cached" => valid with { CachedTokens = -1 },
            "input-overflow" => valid with { InputTokens = long.MaxValue },
            "total-overflow" => valid with { OutputTokens = long.MaxValue - 3 },
            _ => valid
        };
        Task<TokenUsageReport> Read(TokenUsageQuery _, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return scenario switch
            {
                "empty-data" => Task.FromResult(new TokenUsageReport(2, [])),
                "zero-runs" => Task.FromResult(new TokenUsageReport(0, [valid])),
                "negative-runs" => Task.FromResult(new TokenUsageReport(-1, [valid])),
                "oversized" => Task.FromResult(new TokenUsageReport(1, Enumerable.Repeat(valid, 65537).ToArray())),
                "storage-error" => throw new InvalidDataException(Secret),
                "callback-timeout" => throw new OperationCanceledException(Secret),
                _ => Task.FromResult(new TokenUsageReport(1, [valid, point]))
            };
        }
        var result = await AskAsync("""{"days":1,"provider_id":"primary","model_name":"shared","scope":"agent"}""",
            query: Read);
        Assert.True(result.Result.IsError);
        Assert.DoesNotContain("primary", result.Result.Text);
        Assert.DoesNotContain("shared", result.Result.Text);
        Assert.DoesNotContain("by_model", result.Result.Text);
    }

    [Fact]
    public async Task TooManyDistinctModelsFailClosedInsteadOfReportingPartialTotals()
    {
        var points = Enumerable.Range(0, 4097).Select(i => new TokenUsagePoint(Today, "p", $"m{i}", 1, 1, 0)).ToArray();
        var result = await AskAsync("""{"days":1}""", query: (_, _) => Task.FromResult(new TokenUsageReport(4097, points)));
        Assert.True(result.Result.IsError);
        Assert.DoesNotContain("by_model", result.Result.Text);
    }
}
