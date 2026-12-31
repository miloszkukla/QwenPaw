using System.Xml.Linq;
using static QwenPaw.Documents.Tests.PackageFixture;

namespace QwenPaw.Documents.Tests;

public sealed class OfficeReadingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static readonly XNamespace X = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace Rels = "http://schemas.openxmlformats.org/package/2006/relationships";

    private static XElement Link(string kind, string target) =>
        new(Rels + "Relationship", new XAttribute("Id", "custom1"),
            new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/" + kind),
            new XAttribute("Target", target));

    [Fact]
    public async Task WordReadsVisibleRunsBreaksAndHeaders()
    {
        byte[] source = await Edit("brief.docx", new("Agenda", "Item\tOne"), zip =>
        {
            Change(zip, "word/document.xml", root =>
            {
                var paragraph = root.Descendants(W + "p").Last();
                paragraph.Add(new XElement(W + "del", new XElement(W + "r", new XElement(W + "t", "Deleted"))));
                paragraph.Add(new XElement(W + "r", new XElement(W + "rPr", new XElement(W + "vanish")),
                    new XElement(W + "t", "Hidden run")));
                paragraph.Add(new XElement(W + "r", new XElement(W + "br", new XAttribute(W + "type", "page")),
                    new XElement(W + "t", "New page")));
            });
            Add(zip, "word/header1.xml", new XElement(W + "hdr", new XElement(W + "p", new XElement(W + "r",
                new XElement(W + "t", "Header text")))).ToString());
            Add(zip, "word/_rels/document.xml.rels", new XElement(Rels + "Relationships", Link("header", "header1.xml")).ToString());
        });
        var result = await DocumentService.ExtractAsync("brief.docx", source, Token);
        Assert.Equal(2, result.Pages);
        Assert.Equal("Agenda\nItem\tOne\nNew page\nHeader text", result.Text);
    }

    [Fact]
    public async Task SlidesFollowRelationshipOrderAndIncludeSpeakerNotes()
    {
        var source = await Edit("deck.pptx", new("First", "River", [new("Second", "Mountain")]), zip =>
        {
            Change(zip, "ppt/presentation.xml", root =>
            {
                var list = root.Descendants().Single(e => e.Name.LocalName == "sldIdLst");
                list.ReplaceNodes(list.Elements().Reverse().ToArray());
            });
            Change(zip, "ppt/slides/_rels/slide2.xml.rels", root => root.Add(Link("notesSlide", "../notesSlides/notesSlide2.xml")));
            Add(zip, "ppt/notesSlides/notesSlide2.xml", new XElement(A + "notes",
                new XElement(A + "p", new XElement(A + "r", new XElement(A + "t", "Presenter notes")))).ToString());
        });
        var text = await DocumentService.ExtractAsync("deck.pptx", source, Token);
        Assert.Equal(2, text.Pages);
        Assert.StartsWith("[Slide 1]\nSecond\nMountain", text.Text);
        Assert.Contains("[Notes]\nPresenter notes\n[Slide 2]\nFirst\nRiver", text.Text);
    }

    [Fact]
    public async Task SharedRichStringsSparseRowsCachedResultsAndHiddenData()
    {
        var draft = new DocumentDraft("Results", Sheets: [new("Results", [["original"]]), new("Hidden", [["Private data"]])]);
        byte[] source = await Edit("book.xlsx", draft, zip =>
        {
            Change(zip, "xl/workbook.xml", root => root.Descendants(X + "sheet").Last().SetAttributeValue("state", "veryHidden"));
            Change(zip, "xl/_rels/workbook.xml.rels", root => root.Add(Link("sharedStrings", "strings.xml")));
            Add(zip, "xl/strings.xml", new XElement(X + "sst", new XElement(X + "si",
                new XElement(X + "r", new XElement(X + "t", "For")),
                new XElement(X + "r", new XElement(X + "t", "ecast")),
                new XElement(X + "rPh", new XElement(X + "t", "Phonetics")))).ToString());
            Change(zip, "xl/worksheets/sheet1.xml", root =>
            {
                root.Element(X + "cols")!.Add(new XElement(X + "col", new XAttribute("min", 2),
                    new XAttribute("max", 2), new XAttribute("hidden", "1")));
                var data = root.Element(X + "sheetData")!;
                data.ReplaceNodes(
                    new XElement(X + "row",
                        new XElement(X + "c", new XAttribute("r", "A1"), new XAttribute("t", "s"), new XElement(X + "v", "0")),
                        new XElement(X + "c", new XAttribute("r", "B1"), new XElement(X + "v", "999")),
                        new XElement(X + "c", new XAttribute("r", "C1"), new XElement(X + "f", "1+2"), new XElement(X + "v", "3")),
                        new XElement(X + "c", new XAttribute("r", "D1"), new XAttribute("t", "b"), new XElement(X + "v", "1")),
                        new XElement(X + "c", new XAttribute("r", "E1"), new XElement(X + "f", "2+2"))),
                    new XElement(X + "row", new XAttribute("hidden", "1"),
                        new XElement(X + "c", new XElement(X + "v", "42"))));
            });
        });
        var text = await DocumentService.ExtractAsync("book.xlsx", source, Token);
        Assert.Equal(1, text.Pages);
        Assert.Equal("[Results]\nForecast\t\t3\tTRUE\t[formula without cached result]", text.Text);
    }

    [Theory]
    [InlineData("DDEAUTO")]
    [InlineData("INCLUDEPICTURE")]
    [InlineData("MACROBUTTON")]
    public async Task UnsafeWordFieldsRejectedAcrossRuns(string field)
    {
        byte[] source = await Edit("brief.docx", new("Agenda"), zip => Change(zip, "word/document.xml", root =>
        {
            var paragraph = root.Descendants(W + "p").First();
            paragraph.Add(new XElement(W + "r", new XElement(W + "instrText", field[..2])));
            paragraph.Add(new XElement(W + "r", new XElement(W + "instrText", field[2..])));
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("brief.docx", source, Token));
    }

    [Fact]
    public async Task WorkbookRemoteFunctionIsDiscardedWithTheWholePackage()
    {
        var source = await Edit("book.xlsx", new("Status", Sheets: [new("Status", [["sample"]])]), zip =>
            Change(zip, "xl/worksheets/sheet1.xml", root =>
                root.Descendants(X + "c").First().Add(new XElement(X + "f", "WEBSERVICE(A1)"))));
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("book.xlsx", source, Token));
    }

    [Fact]
    public async Task TruncatedPreviewNeverSplitsSurrogatePairs()
    {
        const string heading = "Doc";
        var firstPart = new string('A', 15_997);
        var text = string.Join('\n', firstPart, firstPart, firstPart, "X🌱rest");
        var source = await DocumentService.BuildAsync("notes.docx", new(heading, text), Token);
        var result = await DocumentService.ExtractAsync("notes.docx", source, Token);
        Assert.True(result.Truncated);
        Assert.Equal(DocumentService.MaxCharacters - 1, result.Text.Length);
        Assert.EndsWith("X", result.Text);
        Assert.DoesNotContain('\ufffd', result.Text);
    }
}
