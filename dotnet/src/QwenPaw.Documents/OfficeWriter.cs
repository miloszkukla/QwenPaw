using System.IO.Compression;
using System.Xml.Linq;

namespace QwenPaw.Documents;

internal sealed partial class OfficeWriter(ZipArchive archive)
{
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace X = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private const string Mime = "application/vnd.openxmlformats-officedocument.";
    private readonly List<XElement> overrides = [];

    internal static byte[] Create(DocumentDraft draft, string extension, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var writer = new OfficeWriter(zip);
            string start = extension switch
            {
                ".docx" => writer.Word(draft, token),
                ".xlsx" => writer.Excel(draft.Sheets!, token),
                ".pptx" => writer.Presentation(draft, token),
                _ => throw new ArgumentException("Unsupported Office output format.")
            };
            writer.Finish(start, draft.Title);
        }
        return buffer.ToArray();
    }

    private static XAttribute Ns(string prefix, XNamespace ns) => new(XNamespace.Xmlns + prefix, ns.NamespaceName);

    private void Add(string path, XElement root, string? contentType = null)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Fastest);
        using var output = entry.Open();
        new XDocument(root).Save(output, SaveOptions.DisableFormatting);
        if (contentType != null)
            overrides.Add(new(Types + "Override", new XAttribute("PartName", "/" + path),
                new XAttribute("ContentType", contentType)));
    }

    private static XElement Link(int id, string kind, string target) =>
        new(Relationships + "Relationship", new XAttribute("Id", "rId" + id),
            new XAttribute("Type", kind.StartsWith("http://", StringComparison.Ordinal) ? kind : R.NamespaceName + "/" + kind),
            new XAttribute("Target", target));

    private void Links(string path, IEnumerable<XElement> links) =>
        Add(path, new(Relationships + "Relationships", links));

    private void Finish(string start, string title)
    {
        XNamespace core = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        XNamespace dc = "http://purl.org/dc/elements/1.1/";
        Add("docProps/core.xml", new(core + "coreProperties", Ns("cp", core), Ns("dc", dc), new XElement(dc + "title", title)),
            "application/vnd.openxmlformats-package.core-properties+xml");
        Links("_rels/.rels",
        [
            Link(1, "officeDocument", start),
            Link(2, "http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties", "docProps/core.xml")
        ]);
        Add("[Content_Types].xml", new(Types + "Types",
            new XElement(Types + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(Types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            overrides));
    }

    private string Word(DocumentDraft draft, CancellationToken token)
    {
        static XElement Value(string property, string value) =>
            new(W + property, new XAttribute(W + "val", value));

        static XElement Paragraph(string content, int level)
        {
            var runs = content.Split('\t').Select((part, index) => new XElement(W + "r",
                new XElement(W + "rPr",
                    new XElement(W + "rFonts", new XAttribute(W + "ascii", "Calibri"), new XAttribute(W + "hAnsi", "Calibri")),
                    level == 0 ? null : new XElement(W + "b"),
                    Value("color", level switch { 2 => "122A4B", 1 => "195D73", _ => "25364B" }),
                    Value("sz", level switch { 2 => "46", 1 => "31", _ => "23" })),
                index == 0 ? null : new XElement(W + "tab"),
                new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), part)));
            return new(W + "p", new XElement(W + "pPr", level > 0 ? new XElement(W + "keepNext") : null,
                new XElement(W + "spacing", new XAttribute(W + "before", level == 1 ? 240 : 0),
                    new XAttribute(W + "after", level == 2 ? 300 : 140), new XAttribute(W + "line", 290)),
                level == 1 ? Value("outlineLvl", "0") : null), runs);
        }

        var body = new XElement(W + "body", Paragraph(draft.Title, 2));
        int paragraphs = 1;
        int runs = 1;
        void AddParagraph(string text, int level)
        {
            if (++paragraphs > 5000 || text.Length > 20_000 || (runs += 1 + text.Count(c => c == '\t')) > 12_000)
                throw new ArgumentException("Limit a Word document to 5,000 paragraphs, 12,000 runs and 20,000 characters per paragraph.");
            body.Add(Paragraph(text, level));
        }
        void AddText(string text)
        {
            if (text.Length == 0) return;
            foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
            {
                token.ThrowIfCancellationRequested();
                AddParagraph(line, 0);
            }
        }
        AddText(draft.Text);
        foreach (var section in draft.Sections ?? [])
        {
            AddParagraph(section.Heading, 1);
            AddText(section.Text);
        }
        body.Add(new XElement(W + "sectPr",
            new XElement(W + "pgSz", new XAttribute(W + "w", 11906), new XAttribute(W + "h", 16838)),
            new XElement(W + "pgMar", new XAttribute(W + "top", 1200), new XAttribute(W + "left", 1320),
                new XAttribute(W + "right", 1320), new XAttribute(W + "bottom", 1200),
                new XAttribute(W + "header", 600), new XAttribute(W + "footer", 600), new XAttribute(W + "gutter", 0))));
        const string main = "word/document.xml";
        Add(main, new(W + "document", Ns("w", W), body), Mime + "wordprocessingml.document.main+xml");
        return main;
    }
}
