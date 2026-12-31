namespace QwenPaw.Visual.Tests;

public sealed class RendererTests
{
    private static IReadOnlyList<VisualPage> Render(string text, VisualEffort effort = VisualEffort.Low, int maxPages = 64) =>
        VisualRenderer.Render(text, effort, maxPages, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(VisualEffort.Low, 8, 16, 45)]
    [InlineData(VisualEffort.Medium, 6, 13, 55)]
    [InlineData(VisualEffort.High, 5, 8, 90)]
    public void ReadsAllThreeBundledAtlasesAndWrapsWideCharacters(VisualEffort effort, int width, int height, int lines)
    {
        var page = Assert.Single(Render("ABC中", effort));
        Assert.Equal(5 * width + 8, page.Width);
        Assert.Equal(height + 8, page.Height);
        Assert.Equal(0, page.EscapedCharacters);
        var decoded = PngFixture.Decode(page.Png);
        Assert.Contains(decoded.Rgb, value => value < 128);
        var pages = Render(string.Join('\n', Enumerable.Repeat("X", lines + 1)), effort);
        Assert.Equal(2, pages.Count);
        Assert.Equal(lines * height + 8, pages[0].Height);
        Assert.Equal(height + 8, pages[1].Height);
        Assert.InRange(pages[0].Height, 1, 728);
    }

    [Fact]
    public void UnknownCharactersBecomeReadableEscapesAndControlCharactersHaveNoTint()
    {
        var escaped = Assert.Single(Render("a🌲\u0001"));
        var shown = Assert.Single(Render("a[U+1F332][U+1]"));
        Assert.Equal(2, escaped.EscapedCharacters);
        Assert.Equal(shown.Png, escaped.Png);
        var rgb = PngFixture.Decode(escaped.Png).Rgb;
        for (int offset = 0; offset < rgb.Length; offset += 3)
        {
            Assert.Equal(rgb[offset], rgb[offset + 1]);
            Assert.Equal(rgb[offset], rgb[offset + 2]);
        }
    }

    [Fact]
    public void WrappingIsDeterministicAndNeverSplitsWideGlyphs()
    {
        string text = new string('A', 194) + "中";
        var wrapped = Assert.Single(Render(text));
        Assert.Equal(2 * 16 + 8, wrapped.Height);
        Assert.Equal(194 * 8 + 8, wrapped.Width);
        Assert.Equal(wrapped.Png, Assert.Single(Render(text)).Png);
        Assert.Equal(Assert.Single(Render("a   b\nc")).Png,
            Assert.Single(Render("a\tb\r\nc")).Png);
    }

    [Fact]
    public void RenderingFailsAtomicallyWhenPageBudgetIsInsufficient()
    {
        Assert.Empty(Render(""));
        Assert.Throws<ArgumentException>(() => Render(new string('W', 10_000), maxPages: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render("x", maxPages: 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => Render("x", (VisualEffort)10));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => VisualRenderer.Render("x", cancellationToken: cancel.Token));
    }
}
