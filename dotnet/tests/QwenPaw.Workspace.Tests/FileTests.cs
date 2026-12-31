using System.Text;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Workspace.Tests;

public sealed class FileTests : WorkspaceFixture
{
    [Fact]
    public void ToolSchemasDescribeTheApprovalBoundary()
    {
        var tools = new WorkspaceService(Workspace.Root, allowShell: true).Tools;
        Assert.Equal(tools.Count, tools.DistinctBy(x => x.Name).Count());
        Assert.DoesNotContain(Workspace.Tools, t => t.Name == "execute_shell_command");
        Assert.Equal(["append_file", "edit_file", "execute_shell_command", "save_skill", "write_file"],
            tools.Where(t => t.RequiresApproval).Select(t => t.Name).Order(StringComparer.Ordinal));
        foreach (var tool in tools)
        {
            using var schema = JsonDocument.Parse(tool.Schema);
            Assert.Equal("object", schema.RootElement.GetProperty("type").GetString());
            Assert.False(schema.RootElement.GetProperty("additionalProperties").GetBoolean());
            foreach (var item in schema.RootElement.GetProperty("required").EnumerateArray())
                Assert.True(schema.RootElement.GetProperty("properties").TryGetProperty(item.GetString()!, out _));
        }
    }

    [Fact]
    public async Task ToolRoundTripPreservesIdentityAndLineRanges()
    {
        var write = await Tool("write_file", new { file_path = "notes/plan.md", content = "one\r\ntwo\rthree" });
        Assert.False(write.IsError, write.Text);
        Assert.Equal(Role.Tool, write.Role);
        Assert.Equal("write_file", write.ToolName);
        Assert.Equal("request", write.ToolCallId);
        var read = await Tool("read_file", new { file_path = @"notes\plan.md", start_line = "2", end_line = "2" });
        Assert.False(read.IsError, read.Text);
        Assert.StartsWith("two\n", read.Text);
        Assert.Contains("start_line=3", read.Text);
        Assert.True((await Tool("read_file", new { file_path = "notes/plan.md", start_line = "8" })).IsError);
        Assert.True((await Tool("read_file", new { file_path = "notes/plan.md", end_line = "NaN" })).IsError);
        Assert.False((await Tool("edit_file", new { file_path = "notes/plan.md", old_text = "two", new_text = "2" })).IsError);
        Assert.False((await Tool("append_file", new { file_path = "notes/plan.md", content = "\n4" })).IsError);
        Assert.Equal("one\n2\nthree\n4", (await Tool("read_file", new { file_path = "notes/plan.md" })).Text);
        Assert.True((await Tool("edit_file", new { file_path = "notes/plan.md", old_text = "missing", new_text = "!" })).IsError);
        Assert.Equal("one\r\n2\rthree\n4", await Workspace.ReadTextAsync("notes/plan.md", Ct));
    }

    [Theory]
    [InlineData("first\r\nsecond\r\nthird", "second", "A\nB", "first\r\nA\r\nB\r\nthird")]
    [InlineData("first\rsecond\rthird", "second", "A\nB", "first\rA\rB\rthird")]
    [InlineData("one\ntwo\r\nthree\rfour", "two\nthree\nfour", "2\n3\n4", "one\n2\r\n3\r4")]
    [InlineData("a\r\nb\nc\rd\r\ne", "b\nc\nd", "z\nz\nz\nz", "a\r\nz\nz\nz\nz\r\ne")]
    [InlineData("x\r\nx\nx\r", "x", "m\nn", "m\r\nn\r\nm\nn\nm\rn\r")]
    [InlineData("a\rX\nb", "X", "", "a\r\n\nb")]
    [InlineData("foo foo foo\nlast", "foo", "bar", "bar bar bar\nlast")]
    [InlineData("a\r\nb\r\n", "a\nb", "x\ry", "x\r\ny\r\n")]
    public async Task ReplacementPreservesEveryLineEnding(string original, string oldText, string newText, string expected)
    {
        await Workspace.WriteTextAsync("mix.md", original, Ct);
        await Workspace.EditTextAsync("mix.md", oldText, newText, Ct);
        Assert.Equal(expected, await File.ReadAllTextAsync(Local("mix.md"), Ct));
    }

    [Fact]
    public async Task NewTabularFilesGetBomAndEditsRetainTheOriginalEncoding()
    {
        await Workspace.WriteTextAsync("sheet.csv", "col", Ct);
        var bytes = await File.ReadAllBytesAsync(Local("sheet.csv"), Ct);
        Assert.True(bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble));
        await File.WriteAllTextAsync(Local("plain.csv"), "a", new UTF8Encoding(false), Ct);
        await Workspace.WriteTextAsync("plain.csv", "b", Ct);
        Assert.Equal("b"u8.ToArray(), await File.ReadAllBytesAsync(Local("plain.csv"), Ct));
        var gbk = CodePagesEncodingProvider.Instance.GetEncoding(936)!;
        await File.WriteAllBytesAsync(Local("zh.md"), gbk.GetBytes("项目计划"), Ct);
        await Workspace.EditTextAsync("zh.md", "计划", "目标", Ct);
        Assert.Equal(gbk.GetBytes("项目目标"), await File.ReadAllBytesAsync(Local("zh.md"), Ct));
        await File.WriteAllTextAsync(Local("wide.md"), "one", Encoding.Unicode, Ct);
        await Workspace.AppendTextAsync("wide.md", "two", Ct);
        var wide = await File.ReadAllBytesAsync(Local("wide.md"), Ct);
        Assert.True(wide.AsSpan().StartsWith(Encoding.Unicode.Preamble));
        Assert.Equal("onetwo", await Workspace.ReadTextAsync("wide.md", Ct));
    }

    [Fact]
    public async Task ConcurrentEditsFromTwoInstancesDoNotLoseData()
    {
        var other = new WorkspaceService(Workspace.Root);
        await Task.WhenAll(Enumerable.Range(0, 40).Select(n =>
            (n % 2 == 0 ? other : Workspace).AppendTextAsync("history.md", $"{n}\n", Ct)));
        var lines = await File.ReadAllLinesAsync(Local("history.md"), Ct);
        Assert.Equal(Enumerable.Range(0, 40), lines.Select(int.Parse).Order());
        Assert.Single(Directory.GetFiles(Workspace.Root));
    }

    [Fact]
    public async Task BinaryUploadsRoundTripAndFileManagementDoesNotOverwriteDestinations()
    {
        Workspace.CreateDirectory("assets/incoming");
        byte[] image = [0x89, 0x50, 0x4E, 0x47, 0, 0, 1, 2];
        await Workspace.WriteBytesAsync("assets/incoming/a.png", image, Ct);
        Assert.Equal(image, await Workspace.ReadBytesAsync("assets/incoming/a.png", Ct));
        Assert.True((await Tool("read_file", new { file_path = "assets/incoming/a.png" })).IsError);
        var root = Assert.Single(Workspace.ListFiles());
        Assert.True(root.IsDirectory);
        Assert.Equal("assets", root.Path);
        var nested = Assert.Single(Workspace.ListFiles(recursive: true), item => !item.IsDirectory);
        Assert.Equal("assets/incoming/a.png", nested.Path);
        Assert.Equal(image.Length, nested.Size);
        Workspace.MoveFile(nested.Path, "a.png");
        await Workspace.WriteTextAsync("first.md", "keep", Ct);
        Assert.Throws<IOException>(() => Workspace.MoveFile("a.png", "first.md"));
        Assert.Equal("keep", await Workspace.ReadTextAsync("first.md", Ct));
        Workspace.DeleteFile("a.png");
        Assert.False(File.Exists(Local("a.png")));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{")]
    [InlineData("""{"file_path":"x.md"}""")]
    [InlineData("""{"file_path":"x.md","content":"one","content":"two"}""")]
    [InlineData("""{"file_path":"x.md","content":"one","extra":false}""")]
    [InlineData("""{"file_path":"x.md","content":{}}""")]
    public async Task InvalidToolCallsHaveNoSideEffects(string json)
    {
        var result = await Workspace.ExecuteAsync(new ToolCall("call", "write_file", json), Ct);
        Assert.True(result.IsError);
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task CancellationPreventsWritesAndOversizedReplacementKeepsOriginal()
    {
        await Workspace.WriteTextAsync("notes.md", new string('x', 1000), Ct);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Workspace.WriteTextAsync("notes.md", "new", cts.Token));
        await Assert.ThrowsAsync<IOException>(() => Workspace.EditTextAsync("notes.md", "x", new string('y', 10_000), Ct));
        Assert.Equal(new string('x', 1000), await Workspace.ReadTextAsync("notes.md", Ct));
    }
}
