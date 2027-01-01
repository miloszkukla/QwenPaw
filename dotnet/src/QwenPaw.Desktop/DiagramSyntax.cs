using System.Globalization;
using System.Text;

namespace QwenPaw.Desktop;

internal enum DiagramKind { FlowDown, FlowRight, Sequence }

internal sealed record DiagramNode(string Id, string Label);

internal sealed record DiagramEdge(int From, int To, string? Label, bool Dashed = false);

internal sealed record Diagram(DiagramKind Kind, IReadOnlyList<DiagramNode> Nodes, IReadOnlyList<DiagramEdge> Edges);

/// <summary>Recognize a small, passive Mermaid grammar. Any unsupported statement keeps the entire fence as text.</summary>
internal static class DiagramSyntax
{
    private const int MaxNodes = 12, MaxParticipants = 6, MaxEdges = 16;
    private const string Space = " \t";

    internal static Diagram? Parse(string source)
    {
        if (source is not { Length: > 0 and <= 4096 } || !SafeCharacters(source)) return null;
        var graph = new Graph();
        foreach (var line in source.AsSpan().EnumerateLines())
        {
            var rest = line.Trim(Space);
            if (rest.IsEmpty) continue;
            if (graph.Kind == DiagramKind.Sequence)
            {
                if (!graph.Sequence(rest)) return null;
                continue;
            }

            while (!rest.IsEmpty)
            {
                int end = rest.IndexOf(';');
                var statement = end < 0 ? rest : rest[..end].TrimEnd(Space);
                if (graph.Kind == null)
                {
                    if (!graph.Header(statement) || graph.Kind == DiagramKind.Sequence && end >= 0) return null;
                }
                else if (!graph.Flow(statement)) return null;
                if (end < 0) break;
                rest = rest[(end + 1)..].TrimStart(Space);
            }
        }
        return graph.Finish();
    }

    private static bool SafeCharacters(string source)
    {
        for (int i = 0; i < source.Length; i++)
        {
            if (source[i] is '\t' or '\n') continue;
            if (source[i] == '\r')
            {
                if (++i == source.Length || source[i] != '\n') return false;
                continue;
            }
            if (!Rune.TryGetRuneAt(source, i, out var rune)) return false;
            var category = Rune.GetUnicodeCategory(rune);
            if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
                category == UnicodeCategory.Format && rune.Value is not (0x200C or 0x200D)) return false;
            i += rune.Utf16SequenceLength - 1;
        }
        return true;
    }

    private static bool Take(ref ReadOnlySpan<char> text, string token)
    {
        if (!text.StartsWith(token, StringComparison.Ordinal)) return false;
        text = text[token.Length..].TrimStart(Space);
        return true;
    }

    private static bool Word(ref ReadOnlySpan<char> text, string token) =>
        text.Length > token.Length && text[token.Length] is ' ' or '\t' && Take(ref text, token);

    private static string? Id(ref ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || !(char.IsAsciiLetter(text[0]) || text[0] == '_')) return null;
        int n = 1;
        while (n < text.Length && (char.IsAsciiLetterOrDigit(text[n]) || text[n] == '_')) n++;
        if (n > 40) return null;
        var id = text[..n];
        if (id is "graph" or "flowchart" or "subgraph" or "direction" or "end" or "click" or "callback" or
            "call" or "href" or "link" or "links" or "linkStyle" or "style" or "class" or "classDef" or
            "title" or "accTitle" or "accDescr" or "sequenceDiagram" or "participant" or "actor" or "as" or
            "activate" or "deactivate" or "autonumber" or "loop" or "alt" or "else" or "opt" or "par" or
            "and" or "rect" or "note" or "Note" or "break" or "critical" or "box" or "create" or "destroy")
            return null;
        text = text[n..].TrimStart(Space);
        return id.ToString();
    }

    private static string? Enclosed(ref ReadOnlySpan<char> text, char close, int limit)
    {
        int end = text.IndexOf(close);
        if (end < 0) return null;
        var label = Label(text[..end].Trim(Space), limit);
        text = text[(end + 1)..].TrimStart(Space);
        return label;
    }

    private static string? Label(ReadOnlySpan<char> text, int limit)
    {
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1];
        else if (!text.IsEmpty && text[0] == '(') return null;
        if (text.IsEmpty || text.Length > 1 && text[0] == '_' && text[^1] == '_' ||
            text[0] is '/' or '\'' || text[^1] is '/' or '\'' ||
            text.Contains("%%", StringComparison.Ordinal) || text.Contains("//", StringComparison.Ordinal) ||
            text.Contains("www.", StringComparison.OrdinalIgnoreCase) || text.Contains("__", StringComparison.Ordinal))
            return null;
        bool visible = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c is '\t' or '"' or '<' or '>' or '[' or ']' or '{' or '}' or '|' or ';' or '\\' or '`' or '*' or '~' or '@')
                return null;
            if (c == ':')
            {
                if (i + 1 < text.Length && text[i + 1] != ' ') return null;
                int start = i;
                while (start > 0 && char.IsAsciiLetter(text[start - 1])) start--;
                var name = text[start..i];
                if (name.Equals("javascript", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("vbscript", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("mailto", StringComparison.OrdinalIgnoreCase)) return null;
            }
            if (!char.IsWhiteSpace(c) && char.GetUnicodeCategory(c) is not
                (UnicodeCategory.Format or UnicodeCategory.NonSpacingMark or UnicodeCategory.EnclosingMark)) visible = true;
        }
        if (!visible) return null;
        for (var rest = text; !rest.IsEmpty; rest = rest[StringInfo.GetNextTextElementLength(rest)..])
            if (--limit < 0) return null;
        return text.ToString();
    }

    private sealed class Graph
    {
        internal DiagramKind? Kind { get; private set; }
        private readonly List<DiagramNode> _nodes = [];
        private readonly List<DiagramEdge> _edges = [];
        private readonly Dictionary<string, int> _ids = new(StringComparer.Ordinal);
        private readonly HashSet<int> _defined = [];
        private readonly int[] _reachable = new int[MaxNodes];

        internal bool Header(ReadOnlySpan<char> text)
        {
            if (text is "sequenceDiagram") Kind = DiagramKind.Sequence;
            else if (Word(ref text, "flowchart") || Word(ref text, "graph"))
                Kind = text switch
                {
                    "TD" or "TB" => DiagramKind.FlowDown,
                    "LR" => DiagramKind.FlowRight,
                    _ => null
                };
            return Kind != null;
        }

        private int Add(string id, string? label)
        {
            int index = _nodes.Count;
            _ids.Add(id, index);
            _nodes.Add(new(id, label ?? id));
            if (label != null) _defined.Add(index);
            return index;
        }

        private int FlowNode(ref ReadOnlySpan<char> text)
        {
            if (Id(ref text) is not { } id) return -1;
            string? label = null;
            if (Take(ref text, "[") && (label = Enclosed(ref text, ']', 40)) == null) return -1;
            if (!_ids.TryGetValue(id, out int index)) return _nodes.Count < MaxNodes ? Add(id, label) : -1;
            if (label != null)
            {
                if (!_defined.Add(index) && _nodes[index].Label != label) return -1;
                _nodes[index] = new(id, label);
            }
            return index;
        }

        internal bool Flow(ReadOnlySpan<char> text)
        {
            int from = FlowNode(ref text);
            if (from < 0) return false;
            while (!text.IsEmpty)
            {
                if (_edges.Count == MaxEdges || !Take(ref text, "-->")) return false;
                string? label = null;
                if (Take(ref text, "|") && (label = Enclosed(ref text, '|', 60)) == null) return false;
                int to = FlowNode(ref text);
                if (to < 0 || from == to || (_reachable[to] & (1 << from)) != 0 ||
                    _edges.Any(e => e.From == from && e.To == to)) return false;

                // One bit per node. A new edge extends the paths of its source and all of its predecessors.
                for (int i = 0; i < _nodes.Count; i++)
                    if (i == from || (_reachable[i] & (1 << from)) != 0)
                        _reachable[i] |= (1 << to) | _reachable[to];
                _edges.Add(new(from, to, label));
                from = to;
            }
            return true;
        }

        internal bool Sequence(ReadOnlySpan<char> text)
        {
            if (Word(ref text, "participant"))
            {
                if (_edges.Count != 0 || _nodes.Count == MaxParticipants || Id(ref text) is not { } id ||
                    _ids.ContainsKey(id)) return false;
                string? alias = null;
                if (!text.IsEmpty && (!Word(ref text, "as") || (alias = Label(text, 40)) == null)) return false;
                Add(id, alias);
                return true;
            }

            if (_edges.Count == MaxEdges || Id(ref text) is not { } sender || !_ids.TryGetValue(sender, out int from))
                return false;
            bool dashed = Take(ref text, "-->>");
            if (!dashed && !Take(ref text, "->>") || Id(ref text) is not { } receiver ||
                !_ids.TryGetValue(receiver, out int to) || from == to || !Take(ref text, ":") ||
                Label(text, 60) is not { } message) return false;
            _edges.Add(new(from, to, message, dashed));
            return true;
        }

        internal Diagram? Finish()
        {
            if (Kind == null || _edges.Count == 0) return null;
            if (Kind != DiagramKind.Sequence)
                for (int i = 0; i < _nodes.Count; i++)
                    if (!_edges.Any(e => e.From == i || e.To == i)) return null;
            return new(Kind.Value, _nodes.AsReadOnly(), _edges.AsReadOnly());
        }
    }
}
