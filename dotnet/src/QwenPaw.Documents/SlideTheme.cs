using System.Xml.Linq;

namespace QwenPaw.Documents;

internal sealed partial class OfficeWriter
{
    private static XElement FillColor(string hex) =>
        new(A + "solidFill", new XElement(A + "srgbClr", new XAttribute("val", hex)));

    private static XElement SlideTree() =>
        new(P + "spTree",
            new XElement(P + "nvGrpSpPr",
                new XElement(P + "cNvPr", new XAttribute("id", 1), new XAttribute("name", "")),
                new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
            new XElement(P + "grpSpPr", new XElement(A + "xfrm",
                new XElement(A + "off", new XAttribute("x", 0), new XAttribute("y", 0)),
                new XElement(A + "ext", new XAttribute("cx", 0), new XAttribute("cy", 0)),
                new XElement(A + "chOff", new XAttribute("x", 0), new XAttribute("y", 0)),
                new XElement(A + "chExt", new XAttribute("cx", 0), new XAttribute("cy", 0)))));

    private static XElement Theme()
    {
        string[] names = ["dk1", "lt1", "dk2", "lt2", "accent1", "accent2", "accent3", "accent4", "accent5", "accent6", "hlink", "folHlink"];
        string[] colors = ["122A4B", "FFFFFF", "25364B", "F4F7FA", "195D73", "378877", "CA6F4A", "437B94", "BCD9E6", "EBCF9C", "216D93", "735682"];
        var scheme = new XElement(A + "clrScheme", new XAttribute("name", "Coast"),
            names.Select((name, i) => new XElement(A + name, new XElement(A + "srgbClr", new XAttribute("val", colors[i])))));
        static XElement Fonts(string element) =>
            new(A + element, new XElement(A + "latin", new XAttribute("typeface", "Calibri")),
                new XElement(A + "ea", new XAttribute("typeface", "")), new XElement(A + "cs", new XAttribute("typeface", "")));
        static XElement Fill() => new(A + "solidFill", new XElement(A + "schemeClr", new XAttribute("val", "phClr")));
        var states = Enumerable.Range(1, 3);
        return new(A + "theme", Ns("a", A), new XAttribute("name", "Coast"), new XElement(A + "themeElements", scheme,
            new XElement(A + "fontScheme", new XAttribute("name", "Calibri"), Fonts("majorFont"), Fonts("minorFont")),
            new XElement(A + "fmtScheme", new XAttribute("name", "Coast"),
                new XElement(A + "fillStyleLst", states.Select(_ => Fill())),
                new XElement(A + "lnStyleLst", states.Select(n => new XElement(A + "ln", new XAttribute("w", n * 12700), Fill()))),
                new XElement(A + "effectStyleLst", states.Select(_ => new XElement(A + "effectStyle", new XElement(A + "effectLst")))),
                new XElement(A + "bgFillStyleLst", states.Select(_ => Fill())))));
    }

    private void AddMaster()
    {
        var mapping = new XElement(P + "clrMap", new XAttribute("bg1", "lt1"), new XAttribute("tx1", "dk1"),
            new XAttribute("bg2", "lt2"), new XAttribute("tx2", "dk2"),
            Enumerable.Range(1, 6).Select(i => new XAttribute("accent" + i, "accent" + i)),
            new XAttribute("hlink", "hlink"), new XAttribute("folHlink", "folHlink"));
        Add("ppt/slideMasters/slideMaster1.xml", new(P + "sldMaster", Ns("p", P), Ns("a", A), Ns("r", R),
            new XElement(P + "cSld", SlideTree()), mapping,
            new XElement(P + "sldLayoutIdLst", new XElement(P + "sldLayoutId",
                new XAttribute("id", 2147483649u), new XAttribute(R + "id", "rId1")))),
            Mime + "presentationml.slideMaster+xml");
        Links("ppt/slideMasters/_rels/slideMaster1.xml.rels",
            [Link(1, "slideLayout", "../slideLayouts/slideLayout1.xml"), Link(2, "theme", "../theme/theme1.xml")]);
        Add("ppt/slideLayouts/slideLayout1.xml", new(P + "sldLayout", Ns("p", P), Ns("a", A),
            new XAttribute("type", "blank"), new XAttribute("preserve", "1"),
            new XElement(P + "cSld", new XAttribute("name", "Blank"), SlideTree())),
            Mime + "presentationml.slideLayout+xml");
        Links("ppt/slideLayouts/_rels/slideLayout1.xml.rels", [Link(1, "slideMaster", "../slideMasters/slideMaster1.xml")]);
        Add("ppt/theme/theme1.xml", Theme(), Mime + "theme+xml");
    }
}
