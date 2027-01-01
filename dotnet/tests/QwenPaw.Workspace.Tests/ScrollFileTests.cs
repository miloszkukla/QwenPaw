using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace.Tests;

public sealed class ScrollFileTests : WorkspaceFixture
{
    private const int Limit = 1_000_000;
    private const string Marker = "\n[Output truncated.]";

    private static ToolCall Read(string path, int? start = null, int? end = null) =>
        new("reviewed", "read_file", JsonSerializer.Serialize(new { file_path = path, start_line = start, end_line = end }));

    [Theory]
    [InlineData(0)]
    [InlineData(49_901)]
    [InlineData(50_001)]
    [InlineData(999_999)]
    [InlineData(1_000_000)]
    [InlineData(1_000_001)]
    [InlineData(2_000_000)]
    public async Task SingleLineCapturesOnlyTruncateAboveTheScrollLimit(int length)
    {
        string content = new('a', length);
        await Workspace.WriteTextAsync("review.md", content, Ct);
        var call = Read("review.md");
        IWorkspace executor = Workspace;
        var result = await executor.ExecuteForScrollAsync(call, Ct);
        Assert.False(result.IsError);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.Equal(call.Name, result.ToolName);
        if (length <= Limit) Assert.Equal(content, result.Text);
        else
        {
            Assert.Equal(Limit, result.Text.Length);
            Assert.EndsWith(Marker, result.Text);
            Assert.Equal(content[..(Limit - Marker.Length)], result.Text[..^Marker.Length]);
        }
        var normal = await Workspace.ExecuteAsync(call, Ct);
        Assert.InRange(normal.Text.Length, 0, 50_000);
        if (length > 50_000) Assert.Contains("truncated", normal.Text);
        Assert.Equal("review.md", Assert.Single(Workspace.ListFiles()).Path);
        Assert.Equal(content, await Workspace.ReadTextAsync("review.md", Ct));
    }

    [Theory]
    [InlineData("😀", 1)]
    [InlineData("e\u0301", 1)]
    [InlineData("👩‍🚀", 3)]
    [InlineData("🇨🇦", 2)]
    public async Task TruncationDoesNotLeavePartialTextElements(string element, int units)
    {
        string prefix = new('a', Limit - Marker.Length - units);
        string text = prefix + element + new string('b', 200);
        await Workspace.WriteTextAsync("unicode.md", text, Ct);
        var result = await Workspace.ExecuteForScrollAsync(Read("unicode.md"), Ct);
        Assert.False(result.IsError);
        Assert.Equal(prefix + Marker, result.Text);
        Assert.True(new UTF8Encoding(false, true).GetByteCount(result.Text) > 0);
    }

    [Fact]
    public async Task RangesRetainLineNumbersAndNeverIncludeNeighboringContent()
    {
        string longLine = new('中', 510_000);
        string text = $"exclude-before\r\n{longLine}\rselected\nexclude-after\n";
        await Workspace.WriteTextAsync("range.md", text, Ct);
        var result = await Workspace.ExecuteForScrollAsync(Read("range.md", 2, 3), Ct);
        Assert.Equal(longLine + "\nselected\n[Continue with start_line=4.]", result.Text);
        Assert.Equal("", (await Workspace.ExecuteForScrollAsync(Read("range.md", 5), Ct)).Text);
        var exact = new string('x', Limit);
        await Workspace.WriteTextAsync("exact.md", $"before\n{exact}\nafter", Ct);
        Assert.Equal(exact, (await Workspace.ExecuteForScrollAsync(Read("exact.md", 2, 2), Ct)).Text);
    }

    [Fact]
    public async Task AShortHeaderDoesNotHideTheFollowingOversizedLine()
    {
        string text = "heading\n" + new string('b', Limit + 10) + "\nlast";
        await Workspace.WriteTextAsync("large.md", text, Ct);
        var result = await Workspace.ExecuteForScrollAsync(Read("large.md"), Ct);
        Assert.Equal(Limit, result.Text.Length);
        Assert.StartsWith("heading\nbbb", result.Text);
        Assert.EndsWith(Marker, result.Text);
    }

    [Fact]
    public async Task OversizedMultipleLinesGiveAnExactContinuationInOriginalFileCoordinates()
    {
        string line = new('x', 995);
        var lines = Enumerable.Range(1, 1200).Select(index => $"{index:D4}" + line).ToArray();
        await Workspace.WriteTextAsync("many.md", string.Join("\r\n", lines), Ct);
        var call = Read("many.md", 3, 1100);
        var result = await Workspace.ExecuteForScrollAsync(call, Ct);
        Assert.False(result.IsError);
        Assert.Equal(string.Join('\n', lines[2..1001]) + "\n[Output truncated. Continue with start_line=1002.]", result.Text);
        Assert.InRange(result.Text.Length, 990_000, Limit);
        var next = await Workspace.ExecuteForScrollAsync(Read("many.md", 1002, 1100), Ct);
        Assert.Equal(string.Join('\n', lines[1001..1100]) + "\n[Continue with start_line=1101.]", next.Text);
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(-5, 2)]
    [InlineData(4, 100)]
    [InlineData(5, 10)]
    [InlineData(2, 1)]
    [InlineData(1, -2)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public async Task OrdinaryAndInvalidRangesMatchExistingSemantics(int start, int end)
    {
        await Workspace.WriteTextAsync("range.md", "one\rtwo\r\nthree\n", Ct);
        var read = Read("range.md", start, end);
        var expected = await Workspace.ExecuteAsync(read, Ct);
        var actual = await Workspace.ExecuteForScrollAsync(read, Ct);
        Assert.Equal(expected.IsError, actual.IsError);
        Assert.Equal(expected.Text, actual.Text);
    }

    [Fact]
    public async Task ReviewChecksTheWholeFileEvenBeyondTheRequestedRangeAndCaptureLimit()
    {
        string text = "first-public-line\n" + new string('x', Limit + 100) + "\npassword=opaque-fixture-marker";
        await File.WriteAllTextAsync(Local("article.md"), text, Ct);
        var result = await Workspace.ExecuteForScrollAsync(Read("article.md", 1, 1), Ct);
        Assert.True(result.IsError);
        Assert.Contains("credentials", result.Text);
        Assert.DoesNotContain("first-public-line", result.Text);
        Assert.DoesNotContain("opaque-fixture", result.Text);
    }

    [Fact]
    public async Task ReadGuardsAndTextSizeLimitsAreUnchanged()
    {
        var guarded = new WorkspaceService(Workspace.Root, false, new(ProtectedPaths: ["payroll/"]));
        await Workspace.WriteTextAsync("payroll/plan.md", "restricted-data", Ct);
        await File.WriteAllTextAsync(Path.Combine(Outside, "escape.md"), "restricted-data", Ct);
        await Workspace.WriteBytesAsync("sample.bin", [0, 1, 2], Ct);
        using (var stream = File.Create(Local("huge.md"))) stream.SetLength(8 * 1024 * 1024 + 1);
        foreach (var call in new[]
        {
            Read("payroll/plan.md"), Read("../outside/escape.md"), Read(".env"), Read("sample.bin"), Read("huge.md"),
            new ToolCall("bad", "read_file", """{"file_path":"sample.bin","file_path":"other"}""")
        })
        {
            var result = await guarded.ExecuteForScrollAsync(call, Ct);
            Assert.True(result.IsError);
            Assert.Equal((await guarded.ExecuteAsync(call, Ct)).Text, result.Text);
            Assert.DoesNotContain("restricted-data", result.Text);
        }
        var disabled = new WorkspaceService(Workspace.Root, false, new(DeniedTools: ["read_file"]));
        Assert.True((await disabled.ExecuteForScrollAsync(Read("payroll/plan.md"), Ct)).IsError);
    }

    [Fact]
    public async Task OtherToolsKeepTheirOldCapsAndCancellationPreventsExecution()
    {
        await Workspace.WriteTextAsync("large.md", "needle " + new string('b', 150_000), Ct);
        var search = new ToolCall("search", "grep_search", """{"pattern":"needle"}""");
        var normal = await Workspace.ExecuteAsync(search, Ct);
        var scroll = await Workspace.ExecuteForScrollAsync(search, Ct);
        Assert.Equal(normal.Text, scroll.Text);
        Assert.InRange(scroll.Text.Length, 1, 50_000);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var write = new ToolCall("write", "append_file", """{"file_path":"new.md","content":"never"}""");
        foreach (var call in new[] { Read("large.md"), search, write })
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Workspace.ExecuteForScrollAsync(call, cancelled.Token));
        Assert.False(File.Exists(Local("new.md")));
    }
}
