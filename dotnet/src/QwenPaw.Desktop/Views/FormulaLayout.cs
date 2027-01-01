using Avalonia;
using Avalonia.Media;

namespace QwenPaw.Desktop.Views;

/// <summary>Lay out the parsed notation once, relative to a shared operator axis.</summary>
internal sealed class FormulaLayout(PreviewScene scene)
{
    private static readonly FontFamily Family = new("Cambria Math,STIX Two Math,DejaVu Serif,Times New Roman,serif");
    private static readonly Typeface Upright = new(Family);
    private static readonly Typeface Italic = new(Family, FontStyle.Italic);
    private sealed record Box(double Width, double Above, double Below, Action<double, double> Place)
    {
        internal double Height => Above + Below;
    }

    internal static PreviewScene Build(Formula formula, string source)
    {
        var scene = new PreviewScene(source);
        var box = new FormulaLayout(scene).Arrange(formula, 25);
        if (box.Width > 1450 || box.Height > 360) throw new InvalidDataException();
        scene.Size = new Size(box.Width + 32, box.Height + 28);
        box.Place(16, 14 + box.Above);
        return scene;
    }

    private Box Arrange(Formula formula, double size) => formula switch
    {
        FormulaText text => Atom(text, size),
        FormulaRow row => Row(row, size),
        FormulaFraction fraction => Fraction(fraction, size),
        FormulaScripts scripts => Scripts(scripts, size),
        FormulaRoot root => Root(root, size),
        _ => throw new InvalidDataException()
    };

    private Box Atom(FormulaText text, double size)
    {
        var label = scene.Measure(text.Text, size, text.Italic ? Italic : Upright);
        double above = label.Baseline - size * .28;
        double left = Math.Max(0, label.Display.OverhangLeading);
        double right = Math.Max(0, label.Display.OverhangTrailing);
        return new(label.Width + left + right, above, label.Height - above,
            (x, y) => scene.Labels.Add(new(label, new(x + left, y - above))));
    }

    private Box Row(FormulaRow row, double size)
    {
        var parts = row.Parts;
        var boxes = parts.Select(p => Arrange(p, size)).ToArray();
        if (parts is [FormulaText { Text: "(" or "[" } open, _, FormulaText { Text: ")" or "]" } close] &&
            boxes[1].Height > boxes[0].Height * 1.3)
        {
            double scaled = size * boxes[1].Height / boxes[0].Height;
            boxes[0] = Atom(open, scaled);
            boxes[2] = Atom(close, scaled);
        }
        var offsets = new double[parts.Count];
        double width = 0;
        for (int i = 0; i < parts.Count; i++)
        {
            double gap = parts[i] is FormulaText
                { Text: "=" or "+" or "−" or "∗" or "±" or "∓" or "×" or "·" or "÷" or "<" or ">" or "≤" or "≥" or "≠" or "≈" or "≡" or "→" or "←" or "∈" }
                ? size * .16 : 0;
            offsets[i] = width + (i == 0 ? 0 : gap);
            width = offsets[i] + boxes[i].Width + gap;
        }
        return new(width, boxes.Max(b => b.Above), boxes.Max(b => b.Below), (x, y) =>
        {
            for (int i = 0; i < boxes.Length; i++)
                boxes[i].Place(x + offsets[i], y);
        });
    }

    private Box Fraction(FormulaFraction fraction, double size)
    {
        var top = Arrange(fraction.Numerator, Math.Max(12, size * .88));
        var bottom = Arrange(fraction.Denominator, Math.Max(12, size * .88));
        double gap = Math.Max(3, size * .14);
        double width = Math.Max(top.Width, bottom.Width) + 2 * gap;
        return new(width, top.Height + gap, bottom.Height + gap, (x, y) =>
        {
            top.Place(x + (width - top.Width) / 2, y - gap - top.Below);
            bottom.Place(x + (width - bottom.Width) / 2, y + gap + bottom.Above);
            scene.Lines.Add(new(new(x, y), new(x + width, y), StrokeKind.Math));
        });
    }

    private Box Root(FormulaRoot root, double size)
    {
        var value = Arrange(root.Radicand, size);
        double head = size * .77, width = value.Width + head + 5;
        return new(width, value.Above + 4, value.Below + 2, (x, y) =>
        {
            value.Place(x + head + 2, y);
            double over = y - value.Above - 2;
            Point[] stroke =
            [
                new(x, y + 1), new(x + head * .22, y - 1), new(x + head * .5, y + value.Below),
                new(x + head, over), new(x + width - 1, over)
            ];
            for (int i = 1; i < stroke.Length; i++)
                scene.Lines.Add(new(stroke[i - 1], stroke[i], StrokeKind.Math));
        });
    }

    private Box Scripts(FormulaScripts scripts, double size)
    {
        var value = Arrange(scripts.Base, size);
        double small = Math.Max(12, size * .68);
        var upper = scripts.Superscript is { } sup ? Arrange(sup, small) : null;
        var lower = scripts.Subscript is { } sub ? Arrange(sub, small) : null;
        double rise = Math.Max(size * .14, value.Above - size * .5) + (upper?.Below ?? 0);
        double drop = Math.Max(size * .12, value.Below - size * .35) + (lower?.Above ?? 0);
        return new(value.Width + 2 + Math.Max(upper?.Width ?? 0, lower?.Width ?? 0),
            upper == null ? value.Above : Math.Max(value.Above, rise + upper.Above),
            lower == null ? value.Below : Math.Max(value.Below, drop + lower.Below), (x, y) =>
            {
                value.Place(x, y);
                upper?.Place(x + value.Width + 1, y - rise);
                lower?.Place(x + value.Width + 1, y + drop);
            });
    }
}
