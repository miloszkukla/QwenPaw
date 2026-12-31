using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;
using AddedFont = UglyToad.PdfPig.Writer.PdfDocumentBuilder.AddedFont;

namespace QwenPaw.Documents;

internal static class PdfFiles
{
    internal static int Read(byte[] data, TextBudget output, CancellationToken token)
    {
        if (!data.AsSpan().StartsWith("%PDF-"u8) || data.AsSpan(Math.Max(0, data.Length - 1024)).IndexOf("%%EOF"u8) < 0)
            throw new InvalidDataException("Invalid PDF header or trailer.");
        token.ThrowIfCancellationRequested();
        PdfFilters.CheckNames(data);
        using var pdf = PdfDocument.Open(data, new ParsingOptions
        {
            UseLenientParsing = false, MaxStackDepth = 48, FilterProvider = new PdfFilters(token)
        });
        if (pdf.IsEncrypted || pdf.NumberOfPages < 1)
            throw new InvalidDataException("Choose a nonempty, unencrypted PDF.");
        for (int i = 1; i <= pdf.NumberOfPages; i++)
        {
            token.ThrowIfCancellationRequested();
            if (i > DocumentService.MaxPages || output.Full) { output.Truncated = true; break; }
            var page = pdf.GetPage(i);
            if (page.Letters.Count > 100_000)
                throw new InvalidDataException("The selected PDF page contains too many text objects.");
            string text = ContentOrderTextExtractor.GetText(page);
            if (string.IsNullOrWhiteSpace(text)) continue;
            if (pdf.NumberOfPages > 1) output.Line($"[Page {i}]");
            output.Line(text);
        }
        return pdf.NumberOfPages;
    }

    private static AddedFont Font(PdfDocumentBuilder builder, bool eastAsian)
    {
        string[] candidates = eastAsian
            ? ["/usr/share/fonts/truetype/droid/DroidSansFallbackFull.ttf"]
            : ["/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf", "/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf",
                "/System/Library/Fonts/Supplemental/Arial.ttf"];
        if (!eastAsian && OperatingSystem.IsWindows())
            candidates = [Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "arial.ttf")];
        foreach (var path in candidates)
        {
            if (!Path.IsPathFullyQualified(path)) continue;
            var file = new FileInfo(path);
            if (!file.Exists || file.Length is < 4096 or > 8 * 1024 * 1024) continue;
            byte[] font = File.ReadAllBytes(path);
            if (eastAsian) font = FontMetrics.Expand(font);
            if (builder.CanUseTrueTypeFont(font, out _)) return builder.AddTrueTypeFont(font);
        }
        throw new ArgumentException("No suitable local PDF font is available. Use DOCX for this text.");
    }

    internal static byte[] Create(DocumentDraft draft, CancellationToken token)
    {
        using var builder = new PdfDocumentBuilder();
        var regular = builder.AddStandard14Font(Standard14Font.Helvetica);
        var bold = builder.AddStandard14Font(Standard14Font.HelveticaBold);
        AddedFont? unicode = null;
        AddedFont? cjk = null;
        PdfPageBuilder? page = null;
        int pages = 0;
        double y = 0;

        void StartPage()
        {
            if (++pages > DocumentService.MaxPages) throw new ArgumentException("Limit a PDF to 128 pages.");
            page = builder.AddPage(PageSize.A4);
            page.SetStrokeColor(25, 93, 115).DrawLine(new PdfPoint(52, 796), new PdfPoint(543, 796), 2);
            y = 758;
        }

        static int Script(char value) => value switch { <= '~' => 0, >= '\u2e80' => 2, _ => 1 };

        void WriteLine(string line, int size, bool heading)
        {
            double x = 52;
            for (int start = 0; start < line.Length;)
            {
                int script = Script(line[start]);
                int end = start + 1;
                while (end < line.Length && Script(line[end]) == script) end++;
                var font = script switch
                {
                    1 => unicode ??= Font(builder, false),
                    2 => cjk ??= Font(builder, true),
                    _ => heading ? bold : regular
                };
                var letters = page!.AddText(line[start..end], size, new PdfPoint(x, y), font);
                if (letters.Count > 0) x = letters[^1].EndBaseLine.X;
                start = end;
            }
        }

        void Write(string text, int size, bool heading = false)
        {
            if (text.Length == 0) return;
            foreach (string line in TextLayout.Wrap(text, 475d / size))
            {
                token.ThrowIfCancellationRequested();
                if (line.Any(char.IsSurrogate))
                    throw new ArgumentException("Use DOCX for supplementary Unicode characters.");
                if (y < (heading ? 114 : 59)) StartPage();
                if (heading) page!.SetTextAndFillColor(25, 93, 115);
                else page!.SetTextAndFillColor(37, 54, 75);
                WriteLine(line, size, heading);
                y -= size * 1.45;
            }
            y -= heading ? 7 : 12;
        }

        try
        {
            Write(draft.Title, 23, true);
            Write(draft.Text, 11);
            foreach (var section in draft.Sections ?? [])
            {
                Write(section.Heading, 16, true);
                Write(section.Text, 11);
            }
            token.ThrowIfCancellationRequested();
            return builder.Build();
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not ArgumentException and not OutOfMemoryException)
        {
            throw new ArgumentException("The PDF font cannot represent this text. Use DOCX for this document.", ex);
        }
    }
}
