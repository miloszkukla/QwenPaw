using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace QwenPaw.Data;

/// <summary>Normalized vertical coordinates shared by the SVG export and the native plot.</summary>
public sealed record ChartSeries(string[] Labels, double[] Values, double Scale, double Spacing, int FirstTick, int LastTick)
{
    public double Position(double value) => (value / Scale / Spacing - FirstTick) / (LastTick - FirstTick);
}

public static class Chart
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";
    private const double Left = 120, Right = 952, Top = 128, Bottom = 412;
    private const string Ink = "#172b40", Muted = "#50657a", Accent = "#00766c";

    public static ChartSeries Project(DataResult result, string? x, string? y)
    {
        int xi = Array.IndexOf(result.Columns, x), yi = Array.IndexOf(result.Columns, y);
        if (xi < 0 || yi < 0 || xi == yi || result.Rows.Length is < 1 or > 100)
            throw new DataAnalysisException(DataFailure.Chart);
        int count = result.Rows.Length;
        var labels = new string[count];
        var values = new double[count];
        for (int i = 0; i < count; i++)
        {
            var row = result.Rows[i];
            if (row[xi].ValueKind == JsonValueKind.Null || string.IsNullOrWhiteSpace(row[xi].ToString()) ||
                row[yi].ValueKind != JsonValueKind.Number || !row[yi].TryGetDouble(out values[i]) ||
                !double.IsFinite(values[i]))
                throw new DataAnalysisException(DataFailure.Chart);
            labels[i] = Clean(row[xi].ToString(), 120);
        }
        double scale = values.Max(n => Math.Abs(n));
        if (scale == 0)
            scale = 1;
        double low = Math.Min(0, values.Min() / scale);
        double high = Math.Max(0, values.Max() / scale);
        if (high == low)
            high = 1;
        double spacing = TickSpacing(scale, high - low);
        int startTick = (int)Math.Floor(low / spacing);
        int endTick = (int)Math.Ceiling(high / spacing);
        return new(labels, values, scale, spacing, startTick, endTick);
    }

    internal static byte[] Draw(DataResult result, DataFormat format, string? x, string? y)
    {
        var (labels, values, scale, spacing, startTick, endTick) = Project(result, x, y);
        int count = values.Length;
        double low = startTick * spacing;
        double high = endTick * spacing;
        double step = (Right - Left) / count;
        double X(int i) => Left + (i + 0.5) * step;
        double Y(double unit) => Bottom - (unit - low) / (high - low) * (Bottom - Top);
        double zero = Y(0);
        bool bars = format == DataFormat.Bar;
        string title = Clean(y!, 24) + " by " + Clean(x!, 24);
        string subtitle = $"{Clean(result.Trace.DatasetId, 35)}   ·   {count} {(count == 1 ? "row" : "rows")}" +
            (result.Trace.Truncated ? "   ·   Partial result" : "");
        var svg = new XElement(Svg + "svg", new XAttribute("viewBox", "0 0 1000 550"),
            new XAttribute("width", "1000"), new XAttribute("height", "550"),
            new XAttribute("font-family", "DejaVu Sans, Arial, sans-serif"), new XAttribute("role", "img"),
            new XAttribute("aria-labelledby", "heading summary"),
            new XElement(Svg + "title", new XAttribute("id", "heading"), title),
            new XElement(Svg + "desc", new XAttribute("id", "summary"), subtitle + ". " +
                string.Join(". ", labels.Select((label, i) => label + " " + Number(values[i])))),
            Rect(0, 0, 1000, 550, "#ffffff"), Rect(40, 35, 5, 57, Accent),
            Label(62, 58, title, 26, Ink, weight: 700),
            Label(62, 87, subtitle, 15, Muted),
            Label(950, 57, bars ? "BAR" : "LINE", 13, Accent, "end", 700));
        for (int i = startTick; i <= endTick; i++)
        {
            double unit = i * spacing;
            if (i == 0 || !double.IsFinite(unit * scale))
                continue;
            svg.Add(Line(Left, Y(unit), Right, Y(unit), "#dfe7ed", 1));
            svg.Add(Label(Left - 14, Y(unit) + 5, Number(unit * scale), 14, Muted, "end"));
        }
        svg.Add(Line(Left, zero, Right, zero, "#8ca2b4", 1.5));
        svg.Add(Label(Left - 14, zero + 5, "0", 14, Ink, "end"));
        if (!bars)
        {
            for (int i = 1; i < count; i++)
                svg.Add(Line(X(i - 1), Y(values[i - 1] / scale), X(i), Y(values[i] / scale), Accent, 3));
        }
        int stride = Math.Max(1, (int)Math.Ceiling(count / 8d));
        for (int i = 0; i < count; i++)
        {
            double cx = X(i), cy = Y(values[i] / scale);
            string color = values[i] < 0 && bars ? "#b34c26" : Accent;
            double width = Math.Min(74, step * 0.66);
            var mark = bars
                ? Rect(cx - width / 2, Math.Min(cy, zero), width, Math.Abs(cy - zero), color)
                : new XElement(Svg + "circle", new XAttribute("cx", F(cx)), new XAttribute("cy", F(cy)),
                    new XAttribute("r", count > 60 ? "3" : "5"), new XAttribute("fill", Accent),
                    new XAttribute("stroke", "#ffffff"), new XAttribute("stroke-width", "1.5"));
            svg.Add(new XElement(Svg + "g", new XElement(Svg + "title", labels[i] + " · " + Number(values[i])), mark));
            if (count <= 8)
            {
                string value = Number(values[i]);
                double labelY = cy + (values[i] < 0 ? 20 : -12);
                double box = Math.Min(96, value.Length * 10 + 6);
                if (bars || Enumerable.Range(startTick, endTick - startTick + 1).Any(t => Math.Abs(Y(t * spacing) - labelY + 5) < 9))
                    svg.Add(Rect(cx - box / 2, labelY - 13, box, 17, "#ffffff"));
                svg.Add(Label(cx, labelY, value, 14, Ink, "middle", 600));
            }
            if (i % stride == 0)
                svg.Add(Label(cx, Bottom + 49, Clean(labels[i], 11), 13, Muted, "middle"));
        }
        svg.Add(Line(40, 488, 960, 488, "#dfe7ed", 1));
        svg.Add(Label(40, 519, "QwenPaw Data", 13, Ink, weight: 700));
        svg.Add(Label(960, 519, "Result " + result.Id[..12] + "   ·   Source " + result.Trace.SourceSha256[..12],
            13, Muted, "end"));
        return Encoding.UTF8.GetBytes(svg.ToString(SaveOptions.DisableFormatting));
    }

    private static double TickSpacing(double scale, double range)
    {
        double rough = scale * (range / 5);
        double unit = Math.Pow(10, Math.Floor(Math.Log10(rough)));
        double factor = (rough / unit) switch { <= 1 => 1, <= 2 => 2, <= 2.5 => 2.5, <= 5 => 5, _ => 10 };
        double spacing = factor * (unit / scale);
        return spacing is >= 0.1 and <= 1 ? spacing : 0.25;
    }

    private static string Clean(string value, int width)
    {
        var text = new StringBuilder();
        int count = 0;
        foreach (Rune rune in value.EnumerateRunes())
        {
            if (++count > width)
                return text.Append('…').ToString();
            if (Rune.IsControl(rune) || rune.Value is 0xfffe or 0xffff)
                text.Append(' ');
            else
                text.Append(rune.ToString());
        }
        return text.ToString();
    }

    private static string F(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);
    private static string Number(double value) => value.ToString("G5", CultureInfo.InvariantCulture);

    private static XElement Label(double x, double y, string text, int size, string color,
        string anchor = "start", int weight = 400) =>
        new(Svg + "text", new XAttribute("x", F(x)), new XAttribute("y", F(y)),
            new XAttribute("text-anchor", anchor), new XAttribute("font-size", size),
            new XAttribute("font-weight", weight), new XAttribute("fill", color), text);

    private static XElement Rect(double x, double y, double width, double height, string color) =>
        new(Svg + "rect", new XAttribute("x", F(x)), new XAttribute("y", F(y)),
            new XAttribute("width", F(width)), new XAttribute("height", F(height)), new XAttribute("fill", color));

    private static XElement Line(double x1, double y1, double x2, double y2, string color, double width)
    {
        if (y1 == y2)
            return Rect(x1, y1 - width / 2, x2 - x1, width, color);
        double length = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
        double dx = (y2 - y1) * width / (2 * length), dy = (x1 - x2) * width / (2 * length);
        string points = $"{F(x1 + dx)},{F(y1 + dy)} {F(x2 + dx)},{F(y2 + dy)} " +
            $"{F(x2 - dx)},{F(y2 - dy)} {F(x1 - dx)},{F(y1 - dy)}";
        return new XElement(Svg + "polygon", new XAttribute("points", points), new XAttribute("fill", color));
    }
}
