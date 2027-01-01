using Avalonia;
using Avalonia.Media;

namespace QwenPaw.Desktop.Views;

/// <summary>Place an entire small diagram or leave the original source visible.</summary>
internal sealed class DiagramLayout
{
    private const double Pad = 12;
    private const double BoxHeight = 42;
    private readonly Diagram _diagram;
    private readonly PreviewScene _scene;
    private readonly PreviewLabel[] _nodes;
    private readonly PreviewLabel?[] _labels;
    private readonly double _boxWidth;
    private readonly double _labelWidth;

    private DiagramLayout(Diagram diagram)
    {
        _diagram = diagram;
        string Identify(int index)
        {
            var node = diagram.Nodes[index];
            return node.Id == node.Label ? node.Id : $"{node.Id} ({node.Label})";
        }
        var descriptions = diagram.Edges.Select(e =>
            $"{Identify(e.From)} {(e.Dashed ? "⇢" : "→")} {Identify(e.To)}" + (e.Label == null ? "" : $" · {e.Label}"));
        _scene = new(string.Join("\n", descriptions));
        var heading = new Typeface(FontFamily.Default, weight: FontWeight.SemiBold);
        _nodes = diagram.Nodes.Select(n => _scene.Measure(n.Label, 14, heading)).ToArray();
        _labels = diagram.Edges.Select(e => e.Label == null ? null : _scene.Measure(e.Label, 13, Typeface.Default)).ToArray();
        _boxWidth = Math.Max(90, _nodes.Max(n => n.Width) + 32);
        _labelWidth = _labels.Max(l => l?.Width ?? 0);
        if (_nodes.Any(n => n.Height > BoxHeight - 8) || _labels.Any(l => l?.Height > 30))
            throw new InvalidDataException();
    }

    internal static PreviewScene Build(Diagram diagram)
    {
        var layout = new DiagramLayout(diagram);
        if (diagram.Kind == DiagramKind.Sequence) layout.Sequence();
        else layout.Flow(diagram.Kind == DiagramKind.FlowRight);
        return layout._scene;
    }

    private void PlaceNodes(Point[] centers)
    {
        for (int i = 0; i < centers.Length; i++)
        {
            var at = centers[i];
            _scene.Nodes.Add(new Rect(at.X - _boxWidth / 2, at.Y - BoxHeight / 2, _boxWidth, BoxHeight));
            _scene.Center(_nodes[i], at);
        }
    }

    private void Arrow(Point start, Point end, bool dashed)
    {
        var direction = end - start;
        double length = Math.Sqrt(direction.X * direction.X + direction.Y * direction.Y);
        var unit = new Vector(direction.X / length, direction.Y / length);
        var across = new Vector(-unit.Y, unit.X);
        _scene.Lines.Add(new(start, end, dashed ? StrokeKind.Dashed : StrokeKind.Arrow));
        _scene.Lines.Add(new(end - unit * 8 + across * 4, end, StrokeKind.Arrow));
        _scene.Lines.Add(new(end - unit * 8 - across * 4, end, StrokeKind.Arrow));
    }

    private void Sequence()
    {
        double step = Math.Max(_boxWidth + 32, _labelWidth + 40);
        double height = Pad * 2 + BoxHeight + 60 * _diagram.Edges.Count;
        _scene.Size = new(Pad * 2 + _boxWidth + step * (_nodes.Length - 1), height);
        var centers = Enumerable.Range(0, _nodes.Length)
            .Select(i => new Point(Pad + _boxWidth / 2 + i * step, Pad + BoxHeight / 2)).ToArray();
        PlaceNodes(centers);
        foreach (var at in centers)
            _scene.Lines.Add(new(new(at.X, Pad + BoxHeight), new(at.X, height - Pad), StrokeKind.Lifeline));
        for (int i = 0; i < _diagram.Edges.Count; i++)
        {
            var edge = _diagram.Edges[i];
            double y = Pad + BoxHeight + i * 60 + 46;
            double x1 = centers[edge.From].X, x2 = centers[edge.To].X;
            Arrow(new(x1, y), new(x2, y), edge.Dashed);
            if (_labels[i] is { } label)
                _scene.Center(label, new((x1 + x2) / 2, y - 9 - label.Height / 2), backed: true);
        }
    }

    private void Flow(bool right)
    {
        var edges = _diagram.Edges;
        var predecessors = Enumerable.Range(0, _nodes.Length)
            .Select(i => edges.Where(e => e.To == i).Select(e => e.From).ToArray()).ToArray();
        var rank = new int[_nodes.Length];
        for (int pass = 0; pass < _nodes.Length; pass++)
            foreach (var edge in edges)
                rank[edge.To] = Math.Max(rank[edge.To], rank[edge.From] + 1);
        // Straight edges must not skip layers or pass through an intervening node.
        if (rank.Max() >= _nodes.Length || edges.Any(e => rank[e.To] != rank[e.From] + 1))
            throw new InvalidDataException();

        int layers = rank.Max() + 1;
        var slot = new double[_nodes.Length];
        int lanes = 1;
        for (int level = 0; level < layers; level++)
        {
            var row = Enumerable.Range(0, _nodes.Length).Where(i => rank[i] == level)
                .OrderBy(i => predecessors[i].Length == 0 ? i : predecessors[i].Average(p => slot[p])).ToArray();
            lanes = Math.Max(lanes, row.Length);
            for (int i = 0; i < row.Length; i++) slot[row[i]] = i - (row.Length - 1) / 2.0;
        }
        double across = right ? BoxHeight + 38 : Math.Max(_boxWidth + 32, 2 * (_labelWidth + 24));
        double gap = _labelWidth == 0 ? 48 : right ? _labelWidth + 56 : 76;
        double along = (right ? _boxWidth : BoxHeight) + gap;
        double run = along * (layers - 1), span = across * (lanes - 1);
        _scene.Size = new(2 * Pad + _boxWidth + (right ? run : span), 2 * Pad + BoxHeight + (right ? span : run));
        var centers = new Point[_nodes.Length];
        for (int i = 0; i < _nodes.Length; i++)
        {
            double axis = along * rank[i], cross = span / 2 + slot[i] * across;
            centers[i] = new(Pad + _boxWidth / 2 + (right ? axis : cross), Pad + BoxHeight / 2 + (right ? cross : axis));
        }
        PlaceNodes(centers);

        Point Port(DiagramEdge edge, bool outgoing)
        {
            int id = outgoing ? edge.From : edge.To;
            var links = edges.Where(e => (outgoing ? e.From : e.To) == id)
                .OrderBy(e => slot[outgoing ? e.To : e.From]).ToArray();
            var point = centers[id];
            double sign = outgoing ? 1 : -1;
            double fraction = (Array.IndexOf(links, edge) + 1.0) / (links.Length + 1) - .5;
            return right ? new(point.X + sign * _boxWidth / 2, point.Y + BoxHeight * fraction) :
                new(point.X + _boxWidth * fraction, point.Y + sign * BoxHeight / 2);
        }

        for (int i = 0; i < edges.Count; i++)
        {
            var edge = edges[i];
            if (edges.Any(e => rank[e.From] == rank[edge.From] &&
                (slot[e.From] - slot[edge.From]) * (slot[e.To] - slot[edge.To]) < 0))
                throw new InvalidDataException();
            var start = Port(edge, true);
            var end = Port(edge, false);
            if (Math.Abs(right ? end.Y - start.Y : end.X - start.X) > gap * 1.8)
                throw new InvalidDataException();
            Arrow(start, end, false);
            if (_labels[i] is not { } label) continue;
            var center = new Point((start.X + end.X) / 2, (start.Y + end.Y) / 2);
            // Reject ambiguous labels that could cover a different connector.
            foreach (var other in edges)
            {
                if (other == edge || rank[other.From] != rank[edge.From]) continue;
                var a = Port(other, true);
                var b = Port(other, false);
                double offset = right ? (a.Y + b.Y) / 2 - center.Y : (a.X + b.X) / 2 - center.X;
                double clearance = right ? label.Height + 7 : label.Width + 9;
                // Every connector spans the same gap. Test its nearest approach over the whole label,
                // including the opaque backing, even if the two midpoints are well separated.
                double slope = Math.Abs(right ? b.Y - a.Y : b.X - a.X) / gap;
                double extent = (right ? label.Width : label.Height) / 2 + 4;
                double half = (right ? label.Height : label.Width) / 2 + 4;
                if (Math.Abs(offset) < Math.Max(clearance, half + extent * slope))
                    throw new InvalidDataException();
            }
            _scene.Center(label, center, backed: true);
        }
    }
}
