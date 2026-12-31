using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Plugins.Tests;

public sealed class ProtocolTests : PluginFixture
{
    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"message":""}""")]
    [InlineData("""{"message":"a","message":"b"}""")]
    [InlineData("""{"message":"a","unsupported":1}""")]
    [InlineData("""{"message":"a","count":0}""")]
    [InlineData("""{"message":"a","count":3.5}""")]
    [InlineData("""{"message":"a","mode":"unknown"}""")]
    [InlineData("""{"message":"a","flags":[1]}""")]
    [InlineData("""{"message":"a","flags":[true,false,false]}""")]
    public async Task InvalidArgumentsNeverStartTheWorker(string json)
    {
        var tool = await FixtureBindingAsync();
        var result = await tool.Execute(new ToolCall("id", tool.Definition.Name, json), Ct);
        Assert.True(result.IsError);
        Assert.Contains("schema", result.Text);
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task BoundExecutorCannotBeSubstitutedForAnotherTool()
    {
        var tool = await FixtureBindingAsync();
        var result = await tool.Execute(Call(tool, "no") with { Name = "alternate" }, Ct);
        Assert.True(result.IsError);
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData("Content-Length: 0\r\n\r\n")]
    [InlineData("Content-Length: 01\r\n\r\n{}")]
    [InlineData("Content-Length: 1048577\r\n\r\n")]
    [InlineData("Content-Length:2\r\n\r\n{}")]
    [InlineData("Content-Length: 2\r\nX-Header: 1\r\n\r\n{}")]
    [InlineData("Content-Length: 2\r\nContent-Length: 2\r\n\r\n{}")]
    [InlineData("Content-Length: 2\n\n{}")]
    [InlineData("Content-Length: 999\r\n\r\n{}")]
    public async Task MalformedTransportFailsWithoutRetryingOrExposingMessages(string header)
    {
        Install();
        File.WriteAllBytes(SourceFile("fixture-header"), Encoding.ASCII.GetBytes(header));
        Activate(Catalog);
        var tool = Assert.Single(await Catalog.BindToolsAsync(Chat, Ct));
        var result = await tool.Execute(Call(tool, "untrusted"), Ct);
        Assert.True(result.IsError);
        Assert.DoesNotContain("Content-Length", result.Text);
        Assert.Single(File.ReadAllLines(Marker));
    }

    [Fact]
    public async Task WorkerCannotInvokeHostServicesInsteadOfItsHandshake()
    {
        Install();
        byte[] body = """{"jsonrpc":"2.0","id":"h","method":"workspace.read","params":{"file":"private"}}"""u8.ToArray();
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        File.WriteAllBytes(SourceFile("fixture-header"), [.. header, .. body]);
        Activate(Catalog);
        var tool = Assert.Single(await Catalog.BindToolsAsync(Chat, Ct));
        var result = await tool.Execute(Call(tool, "ignored"), Ct);
        Assert.True(result.IsError);
        Assert.DoesNotContain("private", result.Text);
        Assert.Single(File.ReadAllLines(Marker));
    }

    [Theory]
    [InlineData("throw")]
    [InlineData("wrong-id")]
    public async Task FaultsDoNotExposeWorkerExceptionsOrAcceptOtherReplies(string message)
    {
        var tool = await FixtureBindingAsync();
        var result = await tool.Execute(Call(tool, message), Ct);
        Assert.True(result.IsError);
        Assert.DoesNotContain("Private worker exception", result.Text);
        Assert.DoesNotContain("ignore", result.Text);
        Assert.Single(File.ReadAllLines(Marker));
    }

    [Fact]
    public async Task ErrorResultsArePreservedAndDiagnosticsAreDrained()
    {
        var tool = await FixtureBindingAsync();
        var error = await tool.Execute(Call(tool, "error"), Ct);
        Assert.True(error.IsError);
        Assert.Equal("Expected failure.", error.Text);
        var flooded = await tool.Execute(Call(tool, "flood"), Ct);
        Assert.False(flooded.IsError, flooded.Text);
        Assert.Equal("flood", flooded.Text);
        var longReply = await tool.Execute(Call(tool, "long"), Ct);
        Assert.False(longReply.IsError, longReply.Text);
        Assert.EndsWith("[truncated]", longReply.Text);
        Assert.True(longReply.Text.Length < 51_000);
    }

    [Fact]
    public async Task TimeoutDoesNotRetryAnOperationWithUncertainOutcome()
    {
        var tool = await FixtureBindingAsync(timeout: 1);
        var result = await tool.Execute(Call(tool, "delay"), Ct);
        Assert.True(result.IsError);
        Assert.Contains("timed out", result.Text);
        Assert.Contains("may have run", result.Text);
        var lines = File.ReadAllLines(Marker);
        Assert.Equal(2, lines.Length);
        Assert.Equal("started", lines[1]);
        Assert.False(Directory.Exists(lines[0].Split('|')[1]));
    }

    [Fact]
    public async Task CallerCancellationCleansUpAndPropagates()
    {
        var tool = await FixtureBindingAsync(timeout: 30);
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var task = tool.Execute(Call(tool, "delay"), source.Token);
        await WaitForToolAsync();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        Assert.False(Directory.Exists(File.ReadLines(Marker).First().Split('|')[1]));
    }
}
