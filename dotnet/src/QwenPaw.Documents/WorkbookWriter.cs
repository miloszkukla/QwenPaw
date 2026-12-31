using System.Globalization;
using System.Xml.Linq;

namespace QwenPaw.Documents;

internal sealed partial class OfficeWriter
{
    private static string Column(int position)
    {
        string name = "";
        while (position > 0)
        {
            name = (char)('A' + (--position % 26)) + name;
            position /= 26;
        }
        return name;
    }

    private static XElement ExcelStyles()
    {
        static XElement Font(string color, bool bold) => new(X + "font", bold ? new XElement(X + "b") : null,
            new XElement(X + "sz", new XAttribute("val", 11)), new XElement(X + "color", new XAttribute("rgb", color)),
            new XElement(X + "name", new XAttribute("val", "Calibri")));
        static XElement Fill(string kind, string? color = null) =>
            new(X + "fill", new XElement(X + "patternFill", new XAttribute("patternType", kind),
                color == null ? null : new XElement(X + "fgColor", new XAttribute("rgb", color))));
        static XElement Format(bool header) => new(X + "xf", new XAttribute("numFmtId", 0),
            new XAttribute("fontId", header ? 1 : 0), new XAttribute("fillId", header ? 2 : 0),
            new XAttribute("borderId", 0), new XAttribute("xfId", 0),
            new XAttribute("applyFont", 1), new XAttribute("applyFill", 1),
            new XAttribute("applyAlignment", 1), new XElement(X + "alignment", new XAttribute("wrapText", 1),
                new XAttribute("vertical", "center")));
        return new(X + "styleSheet",
            new XElement(X + "fonts", new XAttribute("count", 2), Font("FF25364B", false), Font("FFFFFFFF", true)),
            new XElement(X + "fills", new XAttribute("count", 3), Fill("none"), Fill("gray125"), Fill("solid", "FF195D73")),
            new XElement(X + "borders", new XAttribute("count", 1), new XElement(X + "border")),
            new XElement(X + "cellStyleXfs", new XAttribute("count", 1), new XElement(X + "xf",
                new XAttribute("numFmtId", 0), new XAttribute("fontId", 0), new XAttribute("fillId", 0), new XAttribute("borderId", 0))),
            new XElement(X + "cellXfs", new XAttribute("count", 2), Format(false), Format(true)),
            new XElement(X + "cellStyles", new XAttribute("count", 1), new XElement(X + "cellStyle",
                new XAttribute("name", "Normal"), new XAttribute("xfId", 0), new XAttribute("builtinId", 0))));
    }

    private static XElement ExcelCell(string value, int row, int column)
    {
        var cell = new XElement(X + "c", new XAttribute("r", Column(column) + row), new XAttribute("s", row == 1 ? 1 : 0));
        // Preserve identifiers, formula-looking input and values outside Excel's precision as literal strings.
        if (row > 1 && value.Length <= 15 && decimal.TryParse(value, NumberStyles.AllowDecimalPoint |
                NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) &&
            number.ToString(CultureInfo.InvariantCulture) == value)
            cell.Add(new XElement(X + "v", value));
        else
            cell.Add(new XAttribute("t", "inlineStr"), new XElement(X + "is",
                new XElement(X + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), value)));
        return cell;
    }

    private string Excel(DocumentSheet[] sheets, CancellationToken token)
    {
        const string main = "xl/workbook.xml";
        var list = new XElement(X + "sheets");
        var links = new List<XElement>();
        for (int i = 0; i < sheets.Length; i++)
        {
            var sheet = sheets[i];
            string path = $"worksheets/sheet{i + 1}.xml";
            links.Add(Link(i + 1, "worksheet", path));
            list.Add(new XElement(X + "sheet", new XAttribute("name", sheet.Name),
                new XAttribute("sheetId", i + 1), new XAttribute(R + "id", "rId" + (i + 1))));
            var data = new XElement(X + "sheetData");
            var widths = new int[sheet.Rows.Max(r => r.Length)];
            for (int j = 0; j < sheet.Rows.Length; j++)
            {
                token.ThrowIfCancellationRequested();
                var row = new XElement(X + "row", new XAttribute("r", j + 1));
                for (int k = 0; k < sheet.Rows[j].Length; k++)
                {
                    var value = sheet.Rows[j][k];
                    widths[k] = Math.Max(widths[k], Math.Clamp(value.Length + 4, 12, 48));
                    row.Add(ExcelCell(value, j + 1, k + 1));
                }
                data.Add(row);
            }
            Add("xl/" + path, new(X + "worksheet",
                new XElement(X + "sheetViews", new XElement(X + "sheetView", new XAttribute("workbookViewId", 0),
                    new XElement(X + "pane", new XAttribute("ySplit", 1), new XAttribute("topLeftCell", "A2"),
                        new XAttribute("activePane", "bottomLeft"), new XAttribute("state", "frozen")))),
                new XElement(X + "cols", widths.Select((width, column) => new XElement(X + "col",
                    new XAttribute("min", column + 1), new XAttribute("max", column + 1),
                    new XAttribute("width", width), new XAttribute("customWidth", 1)))),
                data,
                sheet.Rows.Length > 1 ? new XElement(X + "autoFilter",
                    new XAttribute("ref", $"A1:{Column(widths.Length)}{sheet.Rows.Length}")) : null),
                Mime + "spreadsheetml.worksheet+xml");
        }
        links.Add(Link(sheets.Length + 1, "styles", "styles.xml"));
        Links("xl/_rels/workbook.xml.rels", links);
        Add("xl/styles.xml", ExcelStyles(), Mime + "spreadsheetml.styles+xml");
        Add(main, new(X + "workbook", Ns("r", R),
            new XElement(X + "bookViews", new XElement(X + "workbookView")), list), Mime + "spreadsheetml.sheet.main+xml");
        return main;
    }
}
