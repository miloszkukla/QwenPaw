using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using QwenPaw.Core;
using System.IO.Compression;
using System.Xml.Linq;

namespace QwenPaw.Documents.Tests;

public sealed class RoundTripTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly DocumentDraft Report = new("Field notes", "An initial observation.",
        [new("Forecast", "Bright and clear."), new("Conditions", "Wind speed is steady.")]);
    private static readonly DocumentDraft Workbook = new("Field notes", Sheets:
    [
        new("Weather", [["Code", "Speed", "Unit", "Memo"], ["0024", "14.50", "m/s", "=A1+1"]]),
        new("Café", [["Climate", "温度"], ["Summer", "31"]])
    ]);

    [Theory]
    [InlineData("report.pdf", 1)]
    [InlineData("report.docx", 1)]
    [InlineData("report.pptx", 3)]
    [InlineData("report.xlsx", 2)]
    public async Task RoundTripAndAttachment(string name, int count)
    {
        byte[] bytes = await DocumentService.BuildAsync(name, name.EndsWith(".xlsx") ? Workbook : Report, Token);
        var original = bytes.ToArray();
        var extracted = await DocumentService.ExtractAsync("reports/" + name, bytes, Token);
        Assert.Equal(name, extracted.Name);
        Assert.Equal(count, extracted.Pages);
        Assert.False(extracted.Truncated);
        Assert.Equal(original, bytes);
        if (name.EndsWith(".xlsx"))
        {
            Assert.Contains("[Weather]", extracted.Text);
            Assert.Contains("0024\t14.50\tm/s\t=A1+1", extracted.Text);
            Assert.Contains("[Café]", extracted.Text);
            Assert.Contains("温度", extracted.Text);
        }
        else
        {
            Assert.Contains("Field notes", extracted.Text);
            Assert.Contains("An initial observation.", extracted.Text);
            Assert.Contains("Bright and clear.", extracted.Text);
            Assert.Contains("Wind speed is steady.", extracted.Text);
            Assert.True(extracted.Text.IndexOf("Forecast", StringComparison.Ordinal) <
                extracted.Text.IndexOf("Conditions", StringComparison.Ordinal));
        }
        var attachment = new Attachment(name, extracted.MediaType, Convert.ToBase64String(bytes));
        Assert.Equal(extracted, await DocumentService.ExtractAttachmentAsync(attachment, Token));
    }

    [Theory]
    [InlineData("brief.docx")]
    [InlineData("sheets.xlsx")]
    [InlineData("talk.pptx")]
    public async Task OfficePackageValidatesWithIndependentSdk(string name)
    {
        byte[] bytes = await DocumentService.BuildAsync(name, name.EndsWith(".xlsx") ? Workbook : Report, Token);
        using var buffer = new MemoryStream(bytes, writable: false);
        using OpenXmlPackage package = Path.GetExtension(name) switch
        {
            ".docx" => WordprocessingDocument.Open(buffer, false),
            ".xlsx" => SpreadsheetDocument.Open(buffer, false),
            _ => PresentationDocument.Open(buffer, false)
        };
        var errors = new OpenXmlValidator().Validate(package, Token).Take(5)
            .Select(error => error.Path?.XPath + " " + error.Description).ToArray();
        Assert.True(errors.Length == 0, string.Join("\n", errors));
    }

    [Fact]
    public async Task WorkbookStoresNumbersAndLiteralIdentifiersWithoutFormulas()
    {
        byte[] bytes = await DocumentService.BuildAsync("notes.xlsx", Workbook, Token);
        using var archive = new ZipArchive(new MemoryStream(bytes));
        using var part = archive.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var sheet = XDocument.Load(part);
        var cells = sheet.Descendants().Where(x => x.Name.LocalName == "c").ToDictionary(c => c.Attribute("r")!.Value);
        Assert.Equal("inlineStr", cells["A2"].Attribute("t")?.Value);
        Assert.Equal("14.50", cells["B2"].Elements().Single(x => x.Name.LocalName == "v").Value);
        Assert.Equal("inlineStr", cells["D2"].Attribute("t")?.Value);
        Assert.DoesNotContain(sheet.Descendants(), x => x.Name.LocalName == "f");
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("report.pptx")]
    public async Task LongTextPaginatesAndRetainsLastLine(string name)
    {
        string lines = string.Join("\n", Enumerable.Range(1, 106).Select(i => "Measurement " + i));
        var bytes = await DocumentService.BuildAsync(name, new("Measurements", lines), Token);
        var text = await DocumentService.ExtractAsync(name, bytes, Token);
        Assert.True(text.Pages > 1);
        Assert.Contains("Measurement 106", text.Text);
        Assert.False(text.Truncated);
    }

    [Theory]
    [InlineData("notes.docx")]
    [InlineData("notes.pptx")]
    public async Task OfficePreservesUnicodeAndXmlCharacters(string name)
    {
        const string line = "日本語 & <news> 🌱 Les élèves et le café";
        var bytes = await DocumentService.BuildAsync(name, new("Résultats", line), Token);
        var text = await DocumentService.ExtractAsync(name, bytes, Token);
        Assert.Contains("Résultats", text.Text);
        Assert.Contains(line, text.Text);
    }
}
