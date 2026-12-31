using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Visual;

internal sealed record VisualRow(string Text, int Cells, int Escaped, Role? Tint);
internal sealed record PageLayout(int Width, int Height, int Start, int Count)
{
    internal int Patches => ((Width + 27) / 28) * ((Height + 27) / 28);
}

public static class VisualRenderer
{
    private const int Padding = 4;
    internal const int MaximumCharacters = 524_288;

    public static IReadOnlyList<VisualPage> Render(string text, VisualEffort effort = VisualEffort.Low,
        int maxPages = 64, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        cancellationToken.ThrowIfCancellationRequested();
        if (maxPages is < 1 or > 64 || text.Length > MaximumCharacters)
            throw new ArgumentOutOfRangeException(nameof(maxPages), "Visual rendering exceeds its input budget.");
        if (text.Length == 0) return [];
        var atlas = GlyphAtlas.Get(effort);
        var rows = new List<VisualRow>();
        if (!Append(rows, text, null, atlas, maxPages * atlas.Rows, cancellationToken))
            throw new ArgumentException("The text does not fit the requested page budget.");
        return Layout(rows, rows.Count, atlas).Select(page => Draw(rows, page, atlas, cancellationToken)).ToArray();
    }

    internal static bool Append(List<VisualRow> rows, string text, Role? tint, GlyphAtlas atlas, int maxRows,
        CancellationToken token)
    {
        var line = new StringBuilder(atlas.Columns);
        int cells = 0, escaped = 0;
        bool Finish()
        {
            if (rows.Count >= maxRows) return false;
            rows.Add(new(line.ToString(), cells, escaped, tint));
            line.Clear();
            cells = escaped = 0;
            return true;
        }
        bool Write(char value)
        {
            int width = atlas[value].Cells;
            if (cells + width > atlas.Columns && !Finish()) return false;
            line.Append(value);
            cells += width;
            return true;
        }

        bool carriageReturn = false;
        int seen = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if ((seen++ & 1023) == 0) token.ThrowIfCancellationRequested();
            if (rune.Value == '\n' && carriageReturn)
            {
                carriageReturn = false;
                continue;
            }
            carriageReturn = rune.Value == '\r';
            if (rune.Value is '\r' or '\n')
            {
                if (!Finish()) return false;
            }
            else if (rune.Value == '\t')
            {
                int count = 4 - cells % 4;
                for (int j = 0; j < count; j++) if (!Write(' ')) return false;
            }
            else if (rune.IsBmp && !Rune.IsControl(rune) && atlas.TryGet(rune.Value, out _))
            {
                if (!Write((char)rune.Value)) return false;
            }
            else
            {
                escaped++;
                foreach (char ch in $"[U+{rune.Value:X}]")
                    if (!Write(ch)) return false;
            }
        }
        return Finish();
    }

    internal static PageLayout[] Layout(List<VisualRow> rows, int end, GlyphAtlas atlas)
    {
        var plans = new List<PageLayout>();
        for (int first = 0; first < end; first += atlas.Rows)
        {
            int count = Math.Min(atlas.Rows, end - first);
            int width = 1;
            for (int i = first; i < first + count; i++) width = Math.Max(width, rows[i].Cells);
            plans.Add(new(width * atlas.CellWidth + Padding * 2, count * atlas.LineHeight + Padding * 2, first, count));
        }
        return plans.ToArray();
    }

    internal static VisualPage Draw(List<VisualRow> rows, PageLayout page, GlyphAtlas atlas, CancellationToken token)
    {
        byte[] rgb = new byte[page.Width * page.Height * 3];
        Array.Fill(rgb, byte.MaxValue);
        int escaped = 0;
        for (int i = 0; i < page.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var row = rows[page.Start + i];
            escaped += row.Escaped;
            int x = Padding;
            foreach (char ch in row.Text)
            {
                var glyph = atlas[ch];
                Blit(rgb, page.Width, x, Padding + i * atlas.LineHeight, atlas, glyph, row.Tint, 1);
                x += glyph.Cells * atlas.CellWidth;
            }
        }
        return new(page.Width, page.Height, PortablePng.Encode(rgb, page.Width, page.Height, token), escaped);
    }

    internal static byte[] Challenge(string code, CancellationToken token)
    {
        var atlas = GlyphAtlas.Get(VisualEffort.Low);
        const int scale = 4, padding = 24;
        int width = (atlas.CellWidth + 4) * scale * code.Length - 4 * scale + 2 * padding;
        int height = atlas.LineHeight * scale + 2 * padding;
        byte[] rgb = new byte[width * height * 3];
        Array.Fill(rgb, byte.MaxValue);
        for (int i = 0; i < code.Length; i++)
            Blit(rgb, width, padding + i * (atlas.CellWidth + 4) * scale, padding, atlas, atlas[code[i]], null, scale);
        return PortablePng.Encode(rgb, width, height, token);
    }

    private static void Blit(byte[] rgb, int stride, int x, int y, GlyphAtlas atlas, GlyphAtlas.Glyph glyph, Role? tint, int scale)
    {
        (int red, int green, int blue) = tint switch
        {
            Role.User => (20, 120, 50),
            Role.Assistant => (30, 70, 180),
            Role.Tool => (117, 60, 130),
            _ => (0, 0, 0)
        };
        int width = atlas.CellWidth * glyph.Cells;
        for (int row = 0; row < atlas.LineHeight; row++)
        {
            for (int column = 0; column < width; column++)
            {
                int alpha = atlas.Coverage[glyph.Offset + row * width + column];
                if (alpha == 0) continue;
                for (int yy = 0; yy < scale; yy++)
                {
                    int dst = ((y + row * scale + yy) * stride + x + column * scale) * 3;
                    for (int xx = 0; xx < scale; xx++)
                    {
                        rgb[dst++] = (byte)(255 - (255 - red) * alpha / 255);
                        rgb[dst++] = (byte)(255 - (255 - green) * alpha / 255);
                        rgb[dst++] = (byte)(255 - (255 - blue) * alpha / 255);
                    }
                }
            }
        }
    }
}
