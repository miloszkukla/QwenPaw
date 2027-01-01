using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using QwenPaw.OpenUI;

namespace QwenPaw.Desktop.Views;

public sealed class InteractivePlot : Control
{
    private static readonly IBrush[] Palette = new[] { "#F68124", "#328C80", "#7180DC", "#D46065",
        "#BA8E28", "#9271BE", "#2B8EBA", "#9A775F" }.Select(c => (IBrush)new SolidColorBrush(Color.Parse(c))).ToArray();
    private const double Left = 64, Right = 6, Top = 14, Bottom = 32;
    private readonly Action<string> _details;
    private OpenUiNode _node;
    private int _selected;

    internal InteractivePlot(OpenUiNode node, Action<string> details)
    {
        _node = node;
        _details = details;
        Focusable = true;
        Height = 236;
        ClipToBounds = true;
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
        AutomationProperties.SetHelpText(this, "Use left and right arrows to inspect each category.");
    }

    internal static IBrush ColorAt(int i) => Palette[i % Palette.Length];
    internal static string Describe(OpenUiNode node, int i) => node.Categories[i] + " · " +
        string.Join("   ", node.Series.Select(s => $"{s.Name} {s.Values[i]:G6}"));

    internal void Update(OpenUiNode node, int? selected = null)
    {
        _node = node;
        AutomationProperties.SetName(this, node.Label + " · " + node.ChartType + " chart");
        Select(selected ?? _selected);
    }

    private void Select(int index)
    {
        _selected = Math.Clamp(index, 0, _node.Categories.Count - 1);
        _details(Describe(_node, _selected));
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.Key)
        {
            case Key.Left: Select(_selected - 1); break;
            case Key.Right: Select(_selected + 1); break;
            case Key.Home: Select(0); break;
            case Key.End: Select(_node.Categories.Count - 1); break;
            default: return;
        }
        e.Handled = true;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        Inspect(e.GetPosition(this));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Inspect(e.GetPosition(this));
    }

    private void Inspect(Point p)
    {
        int count = _node.Categories.Count;
        var width = Bounds.Width - Left - Right;
        if (width <= 0) return;
        bool circular = _node.ChartType is "pie" or "donut" or "radar";
        int index = (int)Math.Floor((p.X - Left) / width * count);
        if (circular)
        {
            double progress = (Math.Atan2(p.Y - Bounds.Height / 2, p.X - Bounds.Width / 2) / Math.Tau + 1.25) % 1;
            if (_node.ChartType == "radar") index = (int)Math.Round(progress * count) % count;
            else
            {
                var values = _node.Series[0].Values;
                double target = values.Sum() * progress;
                for (index = 0; index < count - 1; index++)
                    if ((target -= values[index]) < 0) break;
            }
        }
        if (_selected != index && index >= 0 && index < count) Select(index);
    }

    private static StreamGeometry Polygon(IEnumerable<Point> points)
    {
        var geometry = new StreamGeometry();
        using var shape = geometry.Open();
        bool first = true;
        foreach (var p in points)
        {
            if (first) shape.BeginFigure(p, true);
            else shape.LineTo(p);
            first = false;
        }
        shape.EndFigure(true);
        return geometry;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, bottom = Bounds.Height - Bottom, right = width - Right;
        if (right <= Left + 16 || bottom <= Top) return;
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        var node = _node;
        int n = node.Categories.Count;
        IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var item) && item is IBrush brush
            ? brush : Brushes.Gray;
        var muted = Brush("SecondaryBrush");
        var rule = new Pen(Brush("RuleBrush"));
        var bg = Brush("SurfaceBrush");
        var face = new Typeface(TextElement.GetFontFamily(this));
        void Label(string value, double x, double y, double space)
        {
            space = Math.Clamp(space, 1, width);
            var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, 12, muted)
            {
                MaxTextWidth = space, MaxLineCount = 1, TextAlignment = TextAlignment.Center,
                Trimming = TextTrimming.CharacterEllipsis
            };
            context.DrawText(text, new Point(Math.Clamp(x - space / 2, 0, width - space), y - 8));
        }
        double radius = Math.Min(width, Bounds.Height) * 0.39;
        Point Radial(double turn, double ratio) => new(width / 2 + Math.Sin(turn * Math.Tau) * ratio * radius,
            Bounds.Height / 2 - Math.Cos(turn * Math.Tau) * ratio * radius);
        if (node.ChartType is "pie" or "donut")
        {
            var values = node.Series[0].Values;
            double sum = values.Sum(), start = 0;
            for (int i = 0; i < n; i++)
            {
                double arc = values[i] / sum;
                if (arc <= 0) continue;
                int steps = (int)Math.Ceiling(arc * 225) + 1;
                var angles = Enumerable.Range(0, steps + 1).Select(j => start + arc * j / steps).ToArray();
                var points = angles.Select(a => Radial(a, i == _selected ? 1.07 : 1))
                    .Concat(angles.Reverse().Select(a => Radial(a, node.ChartType == "donut" ? 0.56 : 0)));
                context.DrawGeometry(ColorAt(i), new Pen(bg, 1.5), Polygon(points));
                start += arc;
            }
            if (node.ChartType == "donut") Label((values[_selected] / sum).ToString("P0"), width / 2, Bounds.Height / 2, 90);
            return;
        }
        double low = Math.Min(0, node.Series.Min(s => s.Values.Min()));
        double high = Math.Max(0, node.Series.Max(s => s.Values.Max()));
        if (high == low) high = 1;
        double Normalize(double v) => (v - low) / (high - low);
        if (node.ChartType == "radar" && n >= 3)
        {
            var angles = Enumerable.Range(0, n).Select(i => (double)i / n).ToArray();
            for (int j = 1; j <= 4; j++)
                context.DrawGeometry(null, rule, Polygon(angles.Select(a => Radial(a, j / 4d))));
            for (int i = 0; i < n; i++)
            {
                context.DrawLine(rule, Radial(0, 0), Radial(angles[i], 1));
                var label = Radial(angles[i], 1.16);
                if (n <= 8 || i == _selected) Label(node.Categories[i], label.X, label.Y, Math.Min(100, width / 3));
            }
            foreach (var (index, series) in node.Series.Index())
                context.DrawGeometry(null, new Pen(ColorAt(index), 2),
                    Polygon(angles.Select((a, i) => Radial(a, Normalize(series.Values[i])))));
            return;
        }
        double step = (right - Left) / n;
        double X(int i) => Left + (i + 0.5) * step;
        double Y(double value) => bottom - Normalize(value) * (bottom - Top);
        context.DrawRectangle(Brush("AccentSoftBrush"), null,
            new Rect(X(_selected) - step / 2, Top, step, bottom - Top), 5, 5);
        for (int j = 0; j <= 4; j++)
        {
            double v = low + (high - low) * j / 4;
            double y = Y(v);
            context.DrawLine(rule, new(Left, y), new(right, y));
            Label(v.ToString("G4"), Left / 2 - 4, y, Left - 8);
        }
        context.DrawLine(new Pen(muted), new(Left, Y(0)), new(right, Y(0)));
        int stride = Math.Max(1, (int)Math.Ceiling(74 / step));
        for (int i = 0; i < n; i += stride)
            Label(node.Categories[i], X(i), bottom + 19, Math.Min(145, step * stride - 4));

        foreach (var (index, series) in node.Series.Index())
        {
            var color = ColorAt(index);
            var data = series.Values.Select((v, i) => new Point(X(i), Y(v))).ToArray();
            if (node.ChartType == "area")
            {
                using var opacity = context.PushOpacity(0.2);
                context.DrawGeometry(color, null, Polygon([new(X(0), Y(0)), .. data, new(X(n - 1), Y(0))]));
            }
            double bar = Math.Min(64, step * .7) / node.Series.Count;
            for (int i = 0; i < n; i++)
            {
                if (node.ChartType == "bar")
                {
                    double x = X(i) + bar * (index - node.Series.Count / 2d);
                    context.DrawRectangle(color, null, new Rect(x, Math.Min(data[i].Y, Y(0)), bar * .94,
                        Math.Abs(data[i].Y - Y(0))), Math.Min(3, bar / 6), Math.Min(3, bar / 6));
                }
                else
                {
                    if (i > 0 && node.ChartType != "scatter") context.DrawLine(new Pen(color, 2), data[i - 1], data[i]);
                    context.DrawEllipse(color, new Pen(bg), data[i], _selected == i ? 5 : 3, _selected == i ? 5 : 3);
                }
            }
        }
    }
}
