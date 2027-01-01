using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace QwenPaw.Desktop.Views;

/// <summary>A completed, bounded drawing. Render and theme changes never parse model output.</summary>
internal sealed class SnippetPreview : Control
{
    internal PreviewScene Scene { get; }
    private IBrush? _foreground;

    private SnippetPreview(PreviewScene scene)
    {
        Scene = scene;
        Width = scene.Size.Width;
        Height = scene.Size.Height;
        HorizontalAlignment = HorizontalAlignment.Center;
        AutomationProperties.SetName(this, scene.Description);
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
    }

    internal static SnippetPreview? Create(string language, string source)
    {
        try
        {
            var scene = language switch
            {
                "mermaid" when DiagramSyntax.Parse(source) is { } diagram => DiagramLayout.Build(diagram),
                "latex" when FormulaSyntax.Parse(source) is { } formula => FormulaLayout.Build(formula, source),
                _ => null
            };
            return scene?.Fits() == true ? new SnippetPreview(scene) : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A missing font, unsupported expression or invalid layout leaves the original code visible.
            return null;
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        IBrush Brush(string key) => this.TryFindResource(key, ActualThemeVariant, out var item) && item is IBrush brush
            ? brush : Brushes.Gray;
        var text = Brush("TextBrush");
        var stroke = new Pen(text, 1.5);
        var link = new Pen(Brush("AccentTextBrush"), 1.6);
        var dashed = new Pen(link.Brush, 1.6, DashStyle.Dash);
        var lifeline = new Pen(Brush("SubduedBrush"), 1, DashStyle.Dash);
        var fill = Brush("RaisedBrush");
        var paper = Brush("CanvasBrush");
        foreach (var line in Scene.Lines)
        {
            var pen = line.Style switch
            {
                StrokeKind.Math => stroke,
                StrokeKind.Dashed => dashed,
                StrokeKind.Lifeline => lifeline,
                _ => link
            };
            context.DrawLine(pen, line.Start, line.End);
        }
        foreach (var rect in Scene.Nodes)
            context.DrawRectangle(fill, link, rect, 7, 7);
        foreach (var caption in Scene.Labels)
        {
            if (caption.Backed)
                context.DrawRectangle(paper, null, caption.Rect.Inflate(2));
            if (!ReferenceEquals(_foreground, text))
                caption.Text.Display.SetForegroundBrush(text);
            context.DrawText(caption.Text.Display, caption.Origin);
        }
        _foreground = text;
    }
}

internal enum StrokeKind { Arrow, Dashed, Lifeline, Math }
internal readonly record struct PreviewLine(Point Start, Point End, StrokeKind Style);
internal readonly record struct PlacedLabel(PreviewLabel Text, Point Origin, bool Backed = false)
{
    internal Rect Rect => new(Origin, new Size(Text.Width, Text.Height));
}

internal sealed record PreviewLabel(string Value, FormattedText Display)
{
    internal double Width => Display.WidthIncludingTrailingWhitespace;
    internal double Height => Display.Height;
    internal double Baseline => Display.Baseline;
}

internal sealed class PreviewScene(string description)
{
    internal string Description { get; } = description;
    internal Size Size { get; set; }
    internal List<Rect> Nodes { get; } = [];
    internal List<PreviewLine> Lines { get; } = [];
    internal List<PlacedLabel> Labels { get; } = [];
    private int _measures;
    private readonly HashSet<(Typeface, int)> _verified = [];

    internal PreviewLabel Measure(string text, double size, Typeface face)
    {
        if (++_measures > 160 || size is < 11 or > 90 || !double.IsFinite(size) || string.IsNullOrEmpty(text))
            throw new InvalidDataException();
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.IsAscii || !_verified.Add((face, rune.Value))) continue;
            if (_verified.Count > 160 || rune == Rune.ReplacementChar)
                throw new InvalidDataException();
            if (face.GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(rune.Value, out var glyph) && glyph != 0)
                continue;
            if (!FontManager.Current.TryMatchCharacter(rune.Value, face.Style, face.Weight, face.Stretch,
                    face.FontFamily, CultureInfo.CurrentCulture, out var fallback) ||
                !fallback.GlyphTypeface.CharacterToGlyphMap.TryGetGlyph(rune.Value, out glyph) || glyph == 0)
                throw new InvalidDataException();
        }
        var measured = new FormattedText(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, Brushes.Black);
        return new(text, measured);
    }

    internal void Center(PreviewLabel label, Point center, bool backed = false) =>
        Labels.Add(new(label, new(center.X - label.Width / 2, center.Y - label.Height / 2), backed));

    internal bool Fits()
    {
        if (Size.Width is <= 0 or > 2048 || Size.Height is <= 0 or > 1220 ||
            !double.IsFinite(Size.Width + Size.Height) || Labels.Count is 0 or > 160 || Lines.Count > 512)
            return false;
        bool Inside(Point p) => p.X >= 0 && p.Y >= 0 && p.X <= Size.Width && p.Y <= Size.Height;
        return Labels.All(l => Inside(l.Origin) && Inside(l.Rect.BottomRight)) &&
            Lines.All(l => Inside(l.Start) && Inside(l.End)) &&
            Nodes.All(n => Inside(n.TopLeft) && Inside(n.BottomRight));
    }
}
