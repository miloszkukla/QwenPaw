using System.Globalization;
using System.IO.Compression;
using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Documents.Tests;

public sealed class PdfTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static byte[] SimplePdf(string text = "Local sample", string extra = "", bool compress = false, int pages = 1)
    {
        using var buffer = new MemoryStream();
        var offsets = new List<long>();
        void Write(string content) => buffer.Write(Encoding.ASCII.GetBytes(content));
        void BeginObject()
        {
            offsets.Add(buffer.Length);
            Write($"{offsets.Count} 0 obj\n");
        }
        void Object(string value)
        {
            BeginObject();
            Write(value + "\nendobj\n");
        }

        Write("%PDF-1.6\n");
        Object($"<< /Type /Catalog /Pages 2 0 R {extra} >>");
        var kids = string.Join(" ", Enumerable.Range(5, pages).Select(i => $"{i} 0 R"));
        Object($"<< /Type /Pages /Count {pages} /Kids [{kids}] >>");
        Object("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>");
        byte[] stream = Encoding.ASCII.GetBytes(text.Length == 0 ? "" : $"BT /F1 14 Tf 50 700 Td ({text}) Tj ET");
        if (compress)
        {
            using var packed = new MemoryStream();
            using (var zlib = new ZLibStream(packed, CompressionLevel.Optimal, leaveOpen: true)) zlib.Write(stream);
            stream = packed.ToArray();
        }
        BeginObject();
        Write($"<< /Length {stream.Length} {(compress ? "/Filter /FlateDecode" : "")} >>\nstream\n");
        buffer.Write(stream);
        Write("\nendstream\nendobj\n");
        for (int i = 0; i < pages; i++)
            Object("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents 4 0 R >>");
        long position = buffer.Length;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) Write(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{position}\n%%EOF\n");
        return buffer.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrdinaryTextMentioningPdfKeywordsRemainsInert(bool compressed)
    {
        const string text = "Notes on /JS and /OpenAction markers";
        var extracted = await DocumentService.ExtractAsync("notes.PDF", SimplePdf(text, compress: compressed), Token);
        Assert.Equal(text, extracted.Text);
        Assert.False(extracted.Truncated);
    }

    [Theory]
    [InlineData("/OpenAction << >>")]
    [InlineData("/Encrypt << >>")]
    [InlineData("/JS ()")]
    [InlineData("/J#53 ()")]
    [InlineData("/#4AavaScript << >>")]
    [InlineData("/EmbeddedFiles []")]
    [InlineData("/AcroForm << >>")]
    [InlineData("/XFA << >>")]
    [InlineData("/Launch << >>")]
    [InlineData("/RichMedia << >>")]
    [InlineData("/AA << >>")]
    public async Task RejectActiveOrEncryptedDictionaries(string entry)
    {
        var bytes = SimplePdf(extra: entry);
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("brief.pdf", bytes, Token));
    }

    [Fact]
    public async Task EmptyPageHasNoOcrOutput()
    {
        var extracted = await DocumentService.ExtractAsync("scan.pdf", SimplePdf(""), Token);
        Assert.Equal(1, extracted.Pages);
        Assert.Empty(extracted.Text);
        Assert.False(extracted.Truncated);
    }

    [Fact]
    public async Task PdfPageLimitTruncatesPreviewAndReportsFullCount()
    {
        var bytes = SimplePdf(pages: DocumentService.MaxPages + 1);
        var extracted = await DocumentService.ExtractAsync("brief.pdf", bytes, Token);
        Assert.True(extracted.Truncated);
        Assert.Equal(DocumentService.MaxPages + 1, extracted.Pages);
        Assert.Contains($"[Page {DocumentService.MaxPages}]", extracted.Text);
        Assert.DoesNotContain($"[Page {DocumentService.MaxPages + 1}]", extracted.Text);
    }

    [Fact]
    public async Task CompressedPdfExpansionIsBounded()
    {
        var bytes = SimplePdf(new string('F', 600_000), compress: true);
        Assert.True(bytes.Length < 4096);
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("packed.pdf", bytes, Token));
    }

    public static bool HasDroidFont => File.Exists("/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf");

    [Fact(Skip = "The optional Droid Sans Fallback font is missing.", SkipUnless = nameof(HasDroidFont))]
    public async Task EastAsianCompositeGlyphsRemainSearchable()
    {
        var draft = new DocumentDraft("温度", "天気がいいです。 Hello, 世界");
        var bytes = await DocumentService.BuildAsync("notes.pdf", draft, Token);
        var extracted = await DocumentService.ExtractAsync("notes.pdf", bytes, Token);
        Assert.Equal("温度\n天気がいいです。 Hello, 世界", extracted.Text);
    }

    [Fact]
    public async Task UnsupportedSupplementaryGlyphsDoNotSilentlyDisappear()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => DocumentService.BuildAsync("notes.pdf", new("Status", "🌱"), Token));
    }

    [Theory]
    [InlineData("%PDF-1.7")]
    [InlineData("%PDF-1.6\n%%EOF")]
    [InlineData("plain text")]
    public async Task RejectInvalidPdfInput(string text) =>
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DocumentService.ExtractAsync("brief.pdf", Encoding.ASCII.GetBytes(text), Token));
}
