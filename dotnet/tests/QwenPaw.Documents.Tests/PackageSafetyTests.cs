using System.Buffers.Binary;
using System.IO.Compression;
using System.Xml.Linq;
using static QwenPaw.Documents.Tests.PackageFixture;

namespace QwenPaw.Documents.Tests;

public sealed class PackageSafetyTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task Reject(Action<ZipArchive> edit)
    {
        byte[] bytes = await Edit("brief.docx", new("Brief", "Light rain"), edit);
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("brief.docx", bytes, Token));
    }

    [Theory]
    [InlineData("../out.xml")]
    [InlineData("/out.xml")]
    [InlineData("out\\file.xml")]
    [InlineData("dir//data.xml")]
    [InlineData("word/%2e%2e/data.xml")]
    [InlineData("word/document.xml")]
    [InlineData("WORD/Document.xml")]
    [InlineData("word/vbaProject.bin")]
    [InlineData("word/activeX/activeX1.xml")]
    [InlineData("word/embeddings/object.xml")]
    [InlineData("customUI/customUI.xml")]
    [InlineData("media/attachment.exe")]
    [InlineData("media/image.svg")]
    [InlineData("media/content.html")]
    [InlineData("media/script.js")]
    [InlineData("xl/externalLinks/source.xml")]
    [InlineData("xl/connections.xml")]
    public Task UnsafeOrDuplicateNamesAreRejected(string path) => Reject(zip => Add(zip, path, "<data/>"));

    [Theory]
    [InlineData("<!DOCTYPE note [<!ENTITY author 'Text'>]><note>&author;</note>")]
    [InlineData("<!DOCTYPE note SYSTEM 'urn:test'><note/>")]
    [InlineData("<?xml-stylesheet type='text/xsl' href='urn:test'?><note/>")]
    [InlineData("<note><attachedTemplate /></note>")]
    [InlineData("<note><oleObject /></note>")]
    [InlineData("<note><script /></note>")]
    [InlineData("<note><ddeLink /></note>")]
    [InlineData("<note><altChunk /></note>")]
    [InlineData("<note>")]
    public Task AllXmlPartsAreCheckedEvenWhenUnreferenced(string xml) => Reject(zip => Add(zip, "word/extra.xml", xml));

    [Theory]
    [InlineData("https://example.invalid/", "External")]
    [InlineData("file:///outside", "Internal")]
    [InlineData("//remote/share", null)]
    [InlineData("../word/document.xml", null)]
    [InlineData("word/document.xml", "External")]
    [InlineData("word/missing.xml", null)]
    [InlineData("word/document.xml#part", null)]
    public Task UnsafeRelationshipRejected(string target, string? mode) => Reject(zip =>
        Change(zip, "_rels/.rels", root =>
        {
            var relationship = root.Elements().First();
            relationship.SetAttributeValue("Target", target);
            relationship.SetAttributeValue("TargetMode", mode);
        }));

    [Fact]
    public Task DuplicateRelationshipIdsRejected() => Reject(zip => Change(zip, "_rels/.rels",
        root => root.Add(new XElement(root.Elements().First()))));

    [Fact]
    public Task ActiveContentTypeRejected() => Reject(zip => Change(zip, "[Content_Types].xml",
        root => root.Add(new XElement(root.Name.Namespace + "Override",
            new XAttribute("PartName", "/unused.xml"), new XAttribute("ContentType", "application/vnd.ms-office.vbaProject")))));

    [Fact]
    public Task SymlinkRejected() => Reject(zip =>
    {
        var entry = Add(zip, "link.xml", "<data/>");
        entry.ExternalAttributes = unchecked((int)0xa1ff0000);
    });

    [Fact]
    public Task HighCompressionRatioRejected() => Reject(zip =>
        Add(zip, "word/data.xml", "<data>" + new string('A', 1_000_000) + "</data>"));

    [Fact]
    public Task OversizedXmlDepthRejected() => Reject(zip =>
        Add(zip, "word/data.xml", string.Concat(Enumerable.Repeat("<a>", 83)) + string.Concat(Enumerable.Repeat("</a>", 83))));

    [Fact]
    public Task ExcessiveEntryCountRejected() => Reject(zip =>
    {
        for (int i = 0; i < 2048; i++) Add(zip, $"data/{i}.xml", "<item/>");
    });

    [Theory]
    [InlineData(8)]
    [InlineData(16)]
    public async Task EncryptedOrTamperedDirectoryRejected(int field)
    {
        var bytes = await DocumentService.BuildAsync("notes.docx", new("Field notes"), Token);
        int directory = bytes.AsSpan().IndexOf("PK\x01\x02"u8);
        Assert.True(directory > 0);
        if (field == 8)
            BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(directory + field), 1);
        else bytes[directory + field] ^= 0x7f;
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("notes.docx", bytes, Token));
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("report.xlsx")]
    [InlineData("report.pptx")]
    public async Task FormatMismatchRejected(string name)
    {
        var data = await DocumentService.BuildAsync("report.docx", new("Report"), Token);
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync(name, data, Token));
    }

    [Fact]
    public async Task LaterErrorsCannotLeakAnEarlierPreview()
    {
        var bytes = await Edit("report.pptx", new("First", "Public", [new("Second", "More")]), zip =>
            Add(zip, "ppt/slides/data.xml", "<a><script /></a>"));
        await Assert.ThrowsAsync<InvalidDataException>(() => DocumentService.ExtractAsync("slides.pptx", bytes, Token));
    }
}
