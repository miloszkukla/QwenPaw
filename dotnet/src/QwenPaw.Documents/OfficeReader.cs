using System.Globalization;
using System.Xml.Linq;

namespace QwenPaw.Documents;

internal static class OfficeReader
{
    internal static int Read(byte[] data, string extension, TextBudget output, CancellationToken token)
    {
        var package = new OfficePackage(data, extension, token);
        var main = package.Part(package.Main);
        return extension switch
        {
            ".docx" when main.Root?.Name.LocalName == "document" => Word(package, main, output, token),
            ".xlsx" when main.Root?.Name.LocalName == "workbook" => Excel(package, main, output, token),
            ".pptx" when main.Root?.Name.LocalName == "presentation" => Slides(package, main, output, token),
            _ => throw new InvalidDataException("The selected document has the wrong package structure.")
        };
    }

    private static string LinkId(XElement element) => element.Attributes()
        .SingleOrDefault(a => a.Name.LocalName == "id" && a.Name.NamespaceName.EndsWith("/relationships", StringComparison.Ordinal))
        ?.Value ?? throw new InvalidDataException("Missing Office relationship ID.");

    private static bool Concealed(XElement node) => node.Name.LocalName is "del" or "moveFrom" ||
        node.Name.LocalName == "r" && node.Elements().Where(e => e.Name.LocalName == "rPr")
            .SelectMany(e => e.Elements()).Any(p => p.Name.LocalName is "vanish" or "specVanish" &&
                p.Attributes().FirstOrDefault(a => a.Name.LocalName == "val")?.Value is not ("0" or "off" or "false"));

    private static void Paragraphs(XDocument part, TextBudget output, CancellationToken token, bool word)
    {
        foreach (var paragraph in part.Descendants().Where(node => node.Name.LocalName == "p"))
        {
            token.ThrowIfCancellationRequested();
            if (output.Full) { output.Truncated = true; break; }
            if (paragraph.Ancestors().Any(node => node.Name.LocalName is "del" or "p")) continue;
            foreach (var node in paragraph.Descendants())
            {
                if (output.Full) { output.Truncated = true; break; }
                if (word && node.Ancestors().Any(Concealed)) continue;
                switch (node.Name.LocalName)
                {
                    case "t": output.Add(node.Value); break;
                    case "br":
                    case "cr": output.Line(); break;
                    case "tab": output.Add("\t"); break;
                }
            }
            output.Line();
        }
    }

    private static int Word(OfficePackage package, XDocument main, TextBudget output, CancellationToken token)
    {
        if (!main.Root!.Elements().Any(x => x.Name.LocalName == "body"))
            throw new InvalidDataException("Missing Word document body.");
        int pages = 1 + main.Descendants().Count(node => node.Name.LocalName == "lastRenderedPageBreak" ||
            node.Name.LocalName == "br" && node.Attributes().Any(a => a.Name.LocalName == "type" && a.Value == "page"));
        Paragraphs(main, output, token, true);
        foreach (string kind in new[] { "header", "footer", "footnotes", "endnotes" })
            foreach (string path in package.Targets(package.Main, kind).Distinct())
                Paragraphs(package.Part(path), output, token, true);
        return pages;
    }

    private static int Slides(OfficePackage package, XDocument main, TextBudget output, CancellationToken token)
    {
        var slides = main.Descendants().Where(node => node.Name.LocalName == "sldId").ToArray();
        for (int i = 0; i < slides.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (output.Full || i >= DocumentService.MaxPages) { output.Truncated = true; break; }
            var part = package.Resolve(package.Main, "slide", LinkId(slides[i]));
            output.Line($"[Slide {i + 1}]");
            Paragraphs(package.Part(part), output, token, false);
            foreach (var notes in package.Targets(part, "notesSlide"))
            {
                output.Line("[Notes]");
                Paragraphs(package.Part(notes), output, token, false);
            }
        }
        return slides.Length;
    }

    private static string StringValue(XElement node) => string.Concat(node.Descendants()
        .Where(x => x.Name.LocalName == "t" && !x.Ancestors().Any(parent => parent.Name.LocalName == "rPh"))
        .Select(x => x.Value));

    private static string Cell(XElement cell, string[] shared)
    {
        string? type = cell.Attribute("t")?.Value;
        if (type == "inlineStr") return StringValue(cell);
        string? value = cell.Elements().FirstOrDefault(n => n.Name.LocalName == "v")?.Value;
        if (value == null)
            return cell.Elements().Any(n => n.Name.LocalName == "f") ? "[formula without cached result]" : "";
        return type switch
        {
            "s" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int index) && index < shared.Length
                ? shared[index] : throw new InvalidDataException("Invalid workbook shared-string index."),
            "b" => value == "1" ? "TRUE" : "FALSE",
            _ => value
        };
    }

    private static int Column(string? reference, int fallback)
    {
        if (reference == null) return fallback;
        int n = 0;
        foreach (char ch in reference)
        {
            if (!char.IsAsciiLetter(ch)) break;
            n = n * 26 + char.ToUpperInvariant(ch) - 'A' + 1;
            if (n > 16384) throw new InvalidDataException("Invalid worksheet column.");
        }
        return n > 0 ? n : fallback;
    }

    private static bool[] HiddenColumns(XDocument worksheet)
    {
        // Count overlapping hidden ranges without expanding each one into thousands of cells.
        var marker = new int[16386];
        foreach (var column in worksheet.Descendants().Where(n => n.Name.LocalName == "col" &&
            n.Attribute("hidden")?.Value is "1" or "true"))
        {
            if (!int.TryParse(column.Attribute("min")?.Value, out int min) ||
                !int.TryParse(column.Attribute("max")?.Value, out int max) || min < 1 || max > 16384 || max < min)
                throw new InvalidDataException("Invalid hidden column range.");
            marker[min]++;
            marker[max + 1]--;
        }
        var hidden = new bool[16385];
        int depth = 0;
        for (int i = 1; i < hidden.Length; i++)
            hidden[i] = (depth += marker[i]) > 0;
        return hidden;
    }

    private static int Excel(OfficePackage package, XDocument main, TextBudget output, CancellationToken token)
    {
        string[] shared = [];
        string? sharedPart = package.Targets(package.Main, "sharedStrings").SingleOrDefault();
        if (sharedPart != null)
            shared = package.Part(sharedPart).Root!.Elements().Where(n => n.Name.LocalName == "si").Select(StringValue).ToArray();
        var sheets = main.Descendants().Where(n => n.Name.LocalName == "sheet" &&
            n.Attribute("state")?.Value is not ("hidden" or "veryHidden")).ToArray();
        for (int i = 0; i < sheets.Length; i++)
        {
            if (output.Full || i >= DocumentService.MaxPages) { output.Truncated = true; break; }
            var name = sheets[i].Attribute("name")?.Value ?? $"Sheet {i + 1}";
            var sheet = package.Part(package.Resolve(package.Main, "worksheet", LinkId(sheets[i])));
            bool[] hidden = HiddenColumns(sheet);
            output.Line("[" + name + "]");
            foreach (var row in sheet.Descendants().Where(n => n.Name.LocalName == "row"))
            {
                token.ThrowIfCancellationRequested();
                if (output.Full) { output.Truncated = true; break; }
                if (row.Attribute("hidden")?.Value is "1" or "true") continue;
                int previous = 0;
                foreach (var cell in row.Elements().Where(x => x.Name.LocalName == "c"))
                {
                    if (output.Full) { output.Truncated = true; break; }
                    string? reference = cell.Attribute("r")?.Value;
                    int column = Column(reference, previous + 1);
                    if (column <= previous || column > 16384) throw new InvalidDataException("Worksheet cells must be in column order.");
                    int gap = column - previous - (previous == 0 ? 1 : 0);
                    if (gap > 32) output.Add($"\t[{reference}] ");
                    else if (gap > 0) output.Add(new string('\t', gap));
                    if (!hidden[column]) output.Add(Cell(cell, shared));
                    previous = column;
                }
                output.Line();
            }
        }
        return sheets.Length;
    }
}
