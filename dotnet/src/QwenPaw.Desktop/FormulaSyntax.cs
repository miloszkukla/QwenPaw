namespace QwenPaw.Desktop;

internal abstract record Formula;
internal sealed record FormulaRow(IReadOnlyList<Formula> Parts) : Formula;
internal sealed record FormulaText(string Text, bool Italic = false) : Formula;
internal sealed record FormulaFraction(Formula Numerator, Formula Denominator) : Formula;
internal sealed record FormulaRoot(Formula Radicand) : Formula;
internal sealed record FormulaScripts(Formula Base, Formula? Subscript, Formula? Superscript) : Formula;

/// <summary>Passive notation for a single formula. Any unsupported input keeps the entire source in code view.</summary>
internal static class FormulaSyntax
{
    private const int MaxDepth = 8;
    private const int MaxNodes = 128;

    internal static Formula? Parse(string source)
    {
        if (source is not { Length: > 0 and <= 512 } || source.Any(char.IsControl)) return null;
        // Allow a single direction of raw inequalities. A possible tag belongs in the source view.
        int open = source.IndexOf('<');
        if (open >= 0 && source.AsSpan(open + 1).Contains('>')) return null;
        try { return new Reader(source).Expression(0).Value; }
        catch (FormatException) { return null; }
    }

    // Height also counts groups that were already read when a script attaches to their base.
    private readonly record struct Term(Formula Value, int Height = 0);

    private sealed class Reader(string source)
    {
        private int _position;
        private int _nodes;

        private Formula Node(Formula value)
        {
            if (++_nodes > MaxNodes) throw new FormatException();
            return value;
        }

        private char Peek()
        {
            while (_position < source.Length && source[_position] == ' ') _position++;
            return _position == source.Length ? '\0' : source[_position];
        }

        private string Take(bool single = false)
        {
            var c = Peek();
            if (c == '\0') return "";
            int start = _position++;
            if (c == '\\')
            {
                while (_position < source.Length && char.IsAsciiLetter(source[_position])) _position++;
            }
            else if (!single && char.IsAsciiDigit(c))
            {
                while (_position < source.Length && char.IsAsciiDigit(source[_position])) _position++;
                if (_position + 1 < source.Length && source[_position] == '.' && char.IsAsciiDigit(source[_position + 1]))
                {
                    _position++;
                    while (_position < source.Length && char.IsAsciiDigit(source[_position])) _position++;
                }
            }
            return source[start.._position];
        }

        internal Term Expression(int depth, string close = "", bool sized = false)
        {
            if (depth > MaxDepth) throw new FormatException();
            var parts = new List<Formula>();
            int height = 0;
            bool needOperand = true, signed = false;
            while (true)
            {
                string token = Take();
                if (sized && token == @"\right")
                {
                    if (Take() != close) throw new FormatException();
                    break;
                }
                if (!sized && token == close) break;
                if (Operator(token) is { } op)
                {
                    if (op == "," && depth == 0) throw new FormatException();
                    if (needOperand && (signed || op is not ("+" or "−" or "±" or "∓"))) throw new FormatException();
                    signed = needOperand;
                    needOperand = true;
                    parts.Add(Node(new FormulaText(op)));
                    continue;
                }

                var term = Atom(token, depth);
                if (Peek() is '_' or '^') term = Scripts(term, depth);
                height = Math.Max(height, term.Height);
                parts.Add(term.Value);
                signed = needOperand = false;
            }
            if (needOperand) throw new FormatException();
            return new(parts.Count == 1 ? parts[0] : Node(new FormulaRow(parts)), height);
        }

        private Term Scripts(Term basis, int depth)
        {
            Formula? sub = null, sup = null;
            int height = basis.Height;
            while (Peek() is '_' or '^')
            {
                char marker = source[_position++];
                if (depth == MaxDepth || (marker == '_' ? sub : sup) != null) throw new FormatException();
                string token = Take(single: true);
                if (token is "(" or "[" or @"\left") throw new FormatException();
                var script = token == "{" ? Expression(depth + 1, "}") : Atom(token, depth + 1);
                height = Math.Max(height, script.Height);
                if (marker == '_') sub = script.Value;
                else sup = script.Value;
            }
            if (height + 1 + depth > MaxDepth) throw new FormatException();
            return new(Node(new FormulaScripts(basis.Value, sub, sup)), height + 1);
        }

        private Term Argument(int depth)
        {
            if (Take() != "{") throw new FormatException();
            return Expression(depth + 1, "}");
        }

        private Term Atom(string token, int depth)
        {
            if (token == "{")
            {
                var group = Expression(depth + 1, "}");
                return new(group.Value, group.Height + 1);
            }
            if (token is "(" or "[" or @"\left")
            {
                bool sized = token == @"\left";
                string open = sized ? Take() : token;
                string close = open switch { "(" => ")", "[" => "]", _ => throw new FormatException() };
                var body = Expression(depth + 1, close, sized);
                if (close == "]" && Peek() is '(' or '[') throw new FormatException();
                return new(Node(new FormulaRow([Node(new FormulaText(open)), body.Value, Node(new FormulaText(close))])),
                    body.Height + 1);
            }
            if (token == @"\frac")
            {
                var numerator = Argument(depth);
                var denominator = Argument(depth);
                return new(Node(new FormulaFraction(numerator.Value, denominator.Value)),
                    Math.Max(numerator.Height, denominator.Height) + 1);
            }
            if (token == @"\sqrt")
            {
                var radicand = Argument(depth);
                return new(Node(new FormulaRoot(radicand.Value)), radicand.Height + 1);
            }
            if (token == @"\text") return PlainText(depth);
            if (token.Length == 1 && char.IsAsciiLetter(token[0])) return new(Node(new FormulaText(token, true)));
            if (token.Length > 0 && char.IsAsciiDigit(token[0])) return new(Node(new FormulaText(token)));
            if (token is @"\sin" or @"\cos" or @"\tan" or @"\ln" or @"\log" or @"\exp" or @"\lim" or @"\min" or @"\max")
                return new(Node(new FormulaText(token[1..])));
            string value = token switch
            {
                @"\alpha" => "α", @"\beta" => "β", @"\gamma" => "γ", @"\delta" => "δ",
                @"\epsilon" => "ϵ", @"\varepsilon" => "ε", @"\zeta" => "ζ", @"\eta" => "η",
                @"\theta" => "θ", @"\iota" => "ι", @"\kappa" => "κ", @"\lambda" => "λ",
                @"\mu" => "μ", @"\nu" => "ν", @"\xi" => "ξ", @"\pi" => "π",
                @"\rho" => "ρ", @"\sigma" => "σ", @"\tau" => "τ", @"\upsilon" => "υ",
                @"\phi" => "ϕ", @"\varphi" => "φ", @"\chi" => "χ", @"\psi" => "ψ", @"\omega" => "ω",
                @"\Gamma" => "Γ", @"\Delta" => "Δ", @"\Theta" => "Θ", @"\Lambda" => "Λ",
                @"\Xi" => "Ξ", @"\Pi" => "Π", @"\Sigma" => "Σ", @"\Upsilon" => "Υ",
                @"\Phi" => "Φ", @"\Psi" => "Ψ", @"\Omega" => "Ω",
                @"\sum" => "∑", @"\prod" => "∏", @"\int" => "∫", @"\infty" => "∞",
                @"\partial" => "∂", @"\nabla" => "∇", @"\ldots" => "…", @"\cdots" => "⋯",
                _ => throw new FormatException()
            };
            return new(Node(new FormulaText(value, char.IsLower(value[0]))));
        }

        private Term PlainText(int depth)
        {
            if (depth == MaxDepth || Take() != "{") throw new FormatException();
            int start = _position;
            while (_position < source.Length && source[_position] != '}')
            {
                char c = source[_position++];
                if (c == ':' && _position < source.Length && source[_position] is not (' ' or '}'))
                    throw new FormatException();
                if (!char.IsLetterOrDigit(c) && c is not (' ' or '.' or ',' or ':' or '!' or '?' or '-' or '\'' or '='))
                    throw new FormatException();
            }
            if (_position == source.Length) throw new FormatException();
            string text = source[start.._position];
            _position++;
            if (string.IsNullOrWhiteSpace(text) || text.Contains("www.", StringComparison.OrdinalIgnoreCase))
                throw new FormatException();
            return new(Node(new FormulaText(text)), 1);
        }

        private static string? Operator(string token) => token switch
        {
            "+" or "=" or "/" or "<" or ">" or "," => token,
            "-" or "−" => "−", "*" => "∗", @"\pm" or "±" => "±", @"\mp" => "∓",
            @"\times" or "×" => "×", @"\cdot" or "·" => "·", @"\div" or "÷" => "÷",
            @"\le" or @"\leq" or "≤" => "≤", @"\ge" or @"\geq" or "≥" => "≥",
            @"\ne" or @"\neq" or "≠" => "≠", @"\approx" or "≈" => "≈", @"\equiv" => "≡",
            @"\to" or @"\rightarrow" or "→" => "→", @"\leftarrow" => "←", @"\in" => "∈",
            _ => null
        };
    }
}
