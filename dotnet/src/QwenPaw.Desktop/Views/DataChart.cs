using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using QwenPaw.Data;
using DataFormat = QwenPaw.Data.DataFormat;

namespace QwenPaw.Desktop.Views;

/// <summary>A bounded, keyboard-navigable chart of a saved query. No web view or SVG execution.</summary>
public sealed class DataChart : Control
{
    private readonly ChartSeries _series;
    private readonly Action<string> _describe;
    private int _selected = -1;
    private const double Top = 30, Bottom = 42;

    public DataFormat Format { get; }
    public int SelectedIndex => _selected;

    public DataChart(ChartSeries series, DataFormat format, string title, Action<string> describe)
    {
        _series = series;
        Format = format;
        _describe = describe;
        Focusable = true;
        Height = 256;
        ClipToBounds = true;
        AutomationProperties.SetName(this, $"{title} · {format} chart · {series.Values.Length} rows");
        AutomationProperties.SetAutomationId(this, "ResultChart");
        AutomationProperties.SetHelpText(this, "Use left and right arrows to inspect each value.");
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    private double Left => Bounds.Width < 480 ? 60 : 78;
    private double Step => Math.Max(0, Bounds.Width - Left - 12) / _series.Values.Length;

    private void Select(int index)
    {
        if (_selected == index) return;
        _selected = index;
        _describe(index < 0 ? "Point to a value or use the arrow keys." :
            $"{_series.Labels[index]} · {_series.Values[index]:G}   ({index + 1} of {_series.Values.Length})");
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        SelectAt(e);
    }

    private void SelectAt(PointerEventArgs e)
    {
        var position = e.GetPosition(this);
        if (Step <= 0 || position.X < Left || position.X >= Bounds.Width - 12) return;
        Select(Math.Min((int)((position.X - Left) / Step), _series.Values.Length - 1));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        Focus();
        SelectAt(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (!IsFocused) Select(-1);
    }

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        Select(-1);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        int last = _series.Values.Length - 1;
        switch (e.Key)
        {
            case Key.Left: Select(Math.Max(0, _selected - 1)); break;
            case Key.Right: Select(Math.Min(last, _selected + 1)); break;
            case Key.Home: Select(0); break;
            case Key.End: Select(last); break;
            default: return;
        }
        e.Handled = true;
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = Bounds.Width, bottom = Bounds.Height - Bottom, step = Step, left = Left;
        if (width < left + 36 || bottom <= Top) return;
        IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var item) && item is IBrush brush
            ? brush : Brushes.Gray;
        var ink = Brush("TextBrush");
        var muted = Brush("SecondaryBrush");
        var accent = Brush("AccentBrush");
        var negative = Brush("ErrorBrush");
        var background = Brush("SurfaceBrush");
        var rule = new Pen(Brush("RuleBrush"));
        var line = new Pen(Brush("AccentTextBrush"), 2.5);
        var face = new Typeface(TextElement.GetFontFamily(this));
        var culture = CultureInfo.CurrentCulture;
        int count = _series.Values.Length;
        double X(int i) => left + (i + 0.5) * step;
        double Y(double value) => bottom - _series.Position(value) * (bottom - Top);
        double zero = Y(0);
        string Number(double n) => n.ToString("G5", culture);

        void Label(string value, double center, double top, double space, IBrush brush,
            TextAlignment alignment = TextAlignment.Center)
        {
            space = Math.Clamp(space, 1, width);
            var text = new FormattedText(value, culture, FlowDirection.LeftToRight, face, 12, brush)
            {
                MaxTextWidth = space, MaxLineCount = 1, TextAlignment = alignment, Trimming = TextTrimming.CharacterEllipsis
            };
            context.DrawText(text, new Point(Math.Clamp(center - space / 2, 0, width - space), top));
        }

        // A transparent fill makes gaps between plotted points available to pointer hit testing.
        context.DrawRectangle(Brushes.Transparent, null, new Rect(Bounds.Size));
        if (_selected >= 0)
            context.DrawRectangle(Brush("AccentSoftBrush"), null,
                new Rect(X(_selected) - step / 2, Top - 16, step, bottom - Top + 32), 6, 6);
        for (int tick = _series.FirstTick; tick <= _series.LastTick; tick++)
        {
            double value = tick * _series.Spacing * _series.Scale;
            if (!double.IsFinite(value)) continue;
            double y = Y(value);
            context.DrawLine(tick == 0 ? new Pen(muted) : rule, new(left, y), new(width - 12, y));
            Label(Number(value), (left - 12) / 2, y - 8, left - 12, tick == 0 ? ink : muted, TextAlignment.Right);
        }
        var values = _series.Values;
        bool bars = Format == DataFormat.Bar;
        if (!bars)
            for (int i = 1; i < count; i++)
                context.DrawLine(line, new(X(i - 1), Y(values[i - 1])), new(X(i), Y(values[i])));
        int stride = Math.Max(1, (int)Math.Ceiling(80 / step));
        for (int i = 0; i < count; i++)
        {
            double cx = X(i), cy = Y(values[i]);
            var paint = bars && values[i] < 0 ? negative : accent;
            if (bars && values[i] != 0)
            {
                double size = Math.Min(76, step * 0.62);
                double height = Math.Abs(cy - zero);
                double radius = Math.Min(4, Math.Min(size, height) / 2);
                context.DrawRectangle(paint, null, new Rect(cx - size / 2, Math.Min(cy, zero), size, height), radius, radius);
            }
            else
            {
                double radius = _selected == i ? 6 : Math.Clamp(step / 3, 2, 4.5);
                context.DrawEllipse(paint, new Pen(background, 1.5), new Point(cx, cy), radius, radius);
            }
            if (step > 62 || _selected == i)
                Label(Number(values[i]), cx, cy + (values[i] < 0 ? 6 : -23), Math.Min(100, Math.Max(60, step - 4)), ink);
            if (i % stride == 0)
                Label(_series.Labels[i], cx, bottom + 22, Math.Min(170, step * stride - 6), muted);
        }
    }
}
