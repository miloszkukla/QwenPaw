using System.Net;
using System.Text;
using static QwenPaw.Web.Tests.WebFixture;

namespace QwenPaw.Web.Tests;

public sealed class ReadableTests
{
    [Fact]
    public async Task ConvertsStaticMarkupWithoutExecutingScriptsOrLoadingSubresources()
    {
        const string html = """
            <!doctype html>
            <html><head><title>Quick   guide &amp; examples</title>
            <style>body { content: "invisible"; }</style><base href="https://other.example/"></head>
            <body>
            <script>fetch('https://invisible.example/')</script>
            <h2>Get started</h2>
            <p>This is <strong>bold</strong> and <i>italic</i>. See <a href="../page?q=test">the docs</a>.</p>
            <ol start="3"><li>Install<li>Launch<ul><li>Open</li></ul></ol>
            <blockquote>Quoted text</blockquote>
            <pre><code>if (ready) {
                go();
            }</code></pre>
            <table><tr><th>One<th>Two<tr><td>A<td>B</table>
            <img src="https://invisible.example/" alt="invisible">
            <iframe src="https://invisible.example/">invisible</iframe>
            <div hidden>invisible</div><span aria-hidden="true">invisible</span>
            <a href="javascript:alert('invisible')">unsafe link</a>
            </body></html>
            """;
        var handler = new ScriptedHandler(Reply(html, "text/html"));
        using var client = new HttpClient(handler);
        var page = await Page(client);
        Assert.False(page.IsError, page.Text);
        Assert.Equal("page-1", page.ToolCallId);
        Assert.Equal("web_fetch", page.ToolName);
        Assert.Contains("# Quick guide & examples", page.Text);
        Assert.Contains("## Get started", page.Text);
        Assert.Contains("This is **bold** and *italic*. See [the docs](https://example.org/page?q=test).", page.Text);
        Assert.Contains("3. Install\n4. Launch\n  * Open", page.Text);
        Assert.Contains("> Quoted text", page.Text);
        Assert.Contains("```\nif (ready) {\n    go();\n}\n```", page.Text);
        Assert.Contains("| One | Two |\n| A | B |", page.Text);
        Assert.Contains("unsafe link", page.Text);
        Assert.DoesNotContain("invisible", page.Text);
        Assert.DoesNotContain("javascript", page.Text);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task PreservesTextAndIgnoresInvalidLinkSchemesAndHiddenMarkup()
    {
        var handler = new ScriptedHandler(
            Reply("1 < 2\n   <pre>raw</pre>", "text/plain"),
            Reply("<p>Test &lt;value&gt;<br>Line two<p>Next <a href='file:///tmp/secret'>file</a>", "text/html"),
            Reply("<body><style>body{}</style><script>alert()</script></body>", "text/html"));
        using var client = new HttpClient(handler);
        Assert.Contains("1 < 2\n   <pre>raw</pre>", (await Page(client)).Text);
        var html = await Page(client);
        Assert.Contains("Test <value>\nLine two\n\nNext file", html.Text);
        Assert.DoesNotContain("file://", html.Text);
        Assert.Equal("No content extracted from the page.", (await Page(client)).Text);
    }

    [Fact]
    public async Task DecodesDeclaredCharsetAndRejectsBinaryOrUnsupportedEncodings()
    {
        var latin = new HttpResponseMessage { Content = new StringContent("Café", Encoding.Latin1, "text/plain") };
        var unknown = Reply("unknown", "text/plain");
        unknown.Content.Headers.ContentType!.CharSet = "unavailable-encoding";
        var compressed = Reply("compressed", "text/plain");
        compressed.Content.Headers.ContentEncoding.Add("unsupported");
        var handler = new ScriptedHandler(latin, unknown, compressed, Reply("binary", "application/pdf"),
            Reply("binary", "image/png"), Reply("input\0text", "text/plain"),
            new HttpResponseMessage { Content = new ByteArrayContent([1, 2, 3]) });
        using var client = new HttpClient(handler);
        Assert.Contains("Café", (await Page(client)).Text);
        for (int i = 0; i < 6; i++)
            Assert.True((await Page(client)).IsError);
    }

    [Fact]
    public async Task LimitsBytesWithOrWithoutContentLengthAndNeverEchoesFailedRequestDetails()
    {
        var oversized = new byte[PublicNetwork.MaxBodyBytes + 1];
        var streamed = new HttpResponseMessage
        {
            Content = new StreamContent(new ForwardOnlyStream(oversized))
        };
        streamed.Content.Headers.ContentType = new("text/plain");
        Assert.Null(streamed.Content.Headers.ContentLength);
        var handler = new ScriptedHandler(Reply(new string('x', oversized.Length), "text/html"), streamed,
            Reply("private details", "text/plain", 403));
        using var client = new HttpClient(handler);
        for (int i = 0; i < 2; i++)
        {
            var result = await Page(client);
            Assert.True(result.IsError);
            Assert.Contains("2 MiB", result.Text);
        }
        var error = await Page(client, "https://example.org/?private=1");
        Assert.True(error.IsError);
        Assert.DoesNotContain("private", error.Text);
    }

    [Fact]
    public async Task TruncatesMarkdownAtCodePointBoundariesAndBoundsDeepDocuments()
    {
        string longText = string.Concat(Enumerable.Repeat("😀", Readable.Limit));
        var page = await Readable.MarkdownAsync($"<span>R{longText}</span>", new("https://example.org/"), default);
        Assert.True(page.Length <= Readable.Limit);
        Assert.EndsWith("[Content truncated]", page);
        Assert.Equal(page, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(page)));
        string nested = string.Concat(Enumerable.Repeat("<article>", 2048));
        var handler = new ScriptedHandler(Reply($"<p>First</p>{nested}Deep", "text/html"));
        using var client = new HttpClient(handler);
        var deep = await Page(client);
        Assert.True(deep.IsError || deep.Text.Contains("First", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CancelsBeforeParsingAndRefusesExcessiveElementCounts()
    {
        var url = new Uri("https://example.org");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Readable.MarkdownAsync(
            "<p>text</p>", url, new CancellationToken(canceled: true)));
        string large = string.Concat(Enumerable.Repeat("<p>x</p>", 60001));
        var handler = new ScriptedHandler(Reply(large, "text/html"));
        using var client = new HttpClient(handler);
        var result = await Page(client);
        Assert.True(result.IsError);
        Assert.Contains("too many elements", result.Text);
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
