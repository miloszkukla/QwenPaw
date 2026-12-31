using QwenPaw.Core;

namespace QwenPaw.Documents.Tests;

public sealed class DocumentLimitsTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("notes.docm")]
    [InlineData("book.xlsm")]
    [InlineData("deck.pptm")]
    [InlineData("brief.doc")]
    [InlineData("brief.docx.exe")]
    [InlineData("brief.pdf ")]
    [InlineData("brief")]
    public async Task DenyOtherFormats(string path)
    {
        Assert.False(DocumentService.CanRead(path));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => DocumentService.BuildAsync(path, new("Document"), Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => DocumentService.ExtractAsync(path, [1], Token));
    }

    [Theory]
    [InlineData("application/pdf", "%%%")]
    [InlineData("application/pdf", "")]
    [InlineData("image/png", "YQ==")]
    public async Task RejectInvalidAttachment(string mime, string data)
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            DocumentService.ExtractAttachmentAsync(new Attachment("brief.pdf", mime, data), Token));
    }

    [Fact]
    public async Task EmptyOrOversizedDocumentsRejected()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("notes.docx", [], Token));
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("notes.docx",
            new byte[DocumentService.MaxInputBytes + 1], Token));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("List/2026")]
    [InlineData("April:May")]
    [InlineData("A[B]")]
    [InlineData("Bad?")]
    [InlineData("'News")]
    [InlineData("News'")]
    public async Task RejectInvalidSheetNames(string name) =>
        await Assert.ThrowsAnyAsync<ArgumentException>(() => DocumentService.BuildAsync("notes.xlsx",
            new("Status", Sheets: [new(name, [["data"]])]), Token));

    [Fact]
    public async Task RejectOverlappingNamesAndInvalidSheetShapes()
    {
        DocumentDraft[] bad =
        [
            new("Test", Sheets: [new("Costs", [["a"]]), new("COSTS", [["b"]])]),
            new("Test", Sheets: [new("Data", [])]),
            new("Test", Sheets: [new("Data", [[]])]),
            new("Test", Sheets: [new("Data", [new string[257]])]),
            new("Test", Sheets: [new("Data", [[new string('x', 32_768)]])]),
            new("Test", Sheets: [new("Data", [null!])]),
            new("Test", Sheets: [new("Data", [[null!]])]),
            new("Test", Sheets: [null!]),
            new("Test", "Document", Sheets: [new("Data", [["x"]])])
        ];
        foreach (var draft in bad)
            await Assert.ThrowsAnyAsync<ArgumentException>(() => DocumentService.BuildAsync("bad.xlsx", draft, Token));
    }

    [Fact]
    public async Task DraftShapeAndOutputBoundsCheckedBeforePublishing()
    {
        DocumentDraft[] bad =
        [
            new(""), new(new string('t', 161)), new("Bad", "Null\u0000byte"), new("Bad", "\ud800"),
            new("Test", Sections: [null!]), new("Test", Sections: [new("", "text")]),
            new("Bad", new string('x', 128_001)), new("Bad", new string('x', 20_001)),
            new("Bad", new string('\t', 12_001)), new("Bad", new string('\n', 5000)),
            new("Test", Sheets: [new("Unused", [["value"]])])
        ];
        foreach (var draft in bad)
            await Assert.ThrowsAnyAsync<ArgumentException>(() => DocumentService.BuildAsync("bad.docx", draft, Token));
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            DocumentService.BuildAsync("slides.pptx", new("Long", new string('\n', 1281)), Token));
    }
}
