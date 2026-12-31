using System.Xml.Linq;

namespace QwenPaw.Documents;

internal sealed partial class OfficeWriter
{
    private static XElement TextBox(int id, string name, IEnumerable<string> lines, int top, int height,
        int size, string color, bool bold = false)
    {
        var shape = new XElement(P + "sp",
            new XElement(P + "nvSpPr", new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", name)),
                new XElement(P + "cNvSpPr", new XAttribute("txBox", "1")), new XElement(P + "nvPr")),
            new XElement(P + "spPr", new XElement(A + "xfrm",
                new XElement(A + "off", new XAttribute("x", 870000), new XAttribute("y", top)),
                new XElement(A + "ext", new XAttribute("cx", 10452000), new XAttribute("cy", height))),
                new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst")),
                new XElement(A + "noFill")));
        var body = new XElement(P + "txBody",
            new XElement(A + "bodyPr", new XAttribute("wrap", "square"), new XAttribute("lIns", 0), new XAttribute("tIns", 0),
                new XAttribute("rIns", 0), new XAttribute("bIns", 0), new XElement(A + "normAutofit")),
            new XElement(A + "lstStyle"));
        foreach (var line in lines)
        {
            var format = new XElement(A + "rPr", new XAttribute("sz", size * 100), new XAttribute("b", bold ? 1 : 0),
                FillColor(color), new XElement(A + "latin", new XAttribute("typeface", "Calibri")));
            body.Add(new XElement(A + "p", new XElement(A + "r", format, new XElement(A + "t", line))));
        }
        shape.Add(body);
        return shape;
    }

    private static XElement Slide(int index, string title, string[] body)
    {
        var tree = SlideTree();
        bool cover = index == 1;
        string heading = string.Join(' ', title.ReplaceLineEndings("\n").Split('\n')).Replace('\t', ' ');
        int size = heading.Length switch { > 95 => 17, > 60 => 23, > 35 => 29, _ => 36 };
        tree.Add(TextBox(2, "Title", [heading], 655000, 1330000, size, cover ? "FFFFFF" : "122A4B", true));
        tree.Add(TextBox(3, "Content", body, 2110000, 3690000, 20, cover ? "E8F3F4" : "25364B"));
        tree.Add(TextBox(4, "Page number", [$"{index:00}"], 6050000, 330000, 13, cover ? "99DFDA" : "195D73", true));
        return new(P + "sld", Ns("p", P), Ns("a", A),
            new XElement(P + "cSld", new XElement(P + "bg", new XElement(P + "bgPr",
                FillColor(cover ? "122A4B" : "F4F7FA"))), tree));
    }

    private string Presentation(DocumentDraft draft, CancellationToken token)
    {
        const string main = "ppt/presentation.xml";
        AddMaster();
        var ids = new XElement(P + "sldIdLst");
        var links = new List<XElement> { Link(1, "slideMaster", "slideMasters/slideMaster1.xml") };
        int index = 0;
        var sections = new[] { new DocumentSection(draft.Title, draft.Text) }.Concat(draft.Sections ?? []);
        foreach (var section in sections)
        {
            foreach (var lines in TextLayout.Wrap(section.Text, 39).Chunk(10))
            {
                token.ThrowIfCancellationRequested();
                if (++index > DocumentService.MaxPages)
                    throw new ArgumentException("Limit a presentation to 128 slides.");
                string path = $"slides/slide{index}.xml";
                Add("ppt/" + path, Slide(index, section.Heading, lines), Mime + "presentationml.slide+xml");
                Links($"ppt/slides/_rels/slide{index}.xml.rels", [Link(1, "slideLayout", "../slideLayouts/slideLayout1.xml")]);
                links.Add(Link(index + 1, "slide", path));
                ids.Add(new XElement(P + "sldId", new XAttribute("id", 255 + index), new XAttribute(R + "id", "rId" + (index + 1))));
            }
        }
        Add(main, new(P + "presentation", Ns("p", P), Ns("r", R),
            new XElement(P + "sldMasterIdLst", new XElement(P + "sldMasterId",
                new XAttribute("id", 2147483648u), new XAttribute(R + "id", "rId1"))),
            ids, new XElement(P + "sldSz", new XAttribute("cx", 12192000), new XAttribute("cy", 6858000)),
            new XElement(P + "notesSz", new XAttribute("cx", 6858000), new XAttribute("cy", 9144000))),
            Mime + "presentationml.presentation.main+xml");
        Links("ppt/_rels/presentation.xml.rels", links);
        return main;
    }
}
