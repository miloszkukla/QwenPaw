using System.Globalization;
using System.Text.Json;

namespace QwenPaw.Batch;

// A small recursive-descent grammar. References enter as values, never as source text.
internal sealed class Expression
{
    private readonly References _scope;
    private readonly string _text;
    private int _position;
    private int _terms;

    private Expression(string text, References scope)
    {
        if (text.Length > 2048) throw new BatchError("Batch expressions are limited to 2048 characters.");
        _text = text.Trim();
        _scope = scope;
    }

    internal static (string Name, JsonElement Value) Assign(string text, References scope)
    {
        var parser = new Expression(text, scope);
        string name = parser.Identifier();
        if (name.Length == 0 || !parser.Match("="))
            throw new BatchError("set_var requires a simple assignment expression.");
        string rhs = parser._text[parser._position..].Trim();
        if (rhs.Length == 0) throw new BatchError("Missing assignment value.");
        if (rhs.Contains(' ') && char.IsLetter(rhs[0]) && rhs.All(c => char.IsLetterOrDigit(c) || c is ' ' or '_'))
            return (name, JsonSerializer.SerializeToElement(rhs));
        var value = parser.Sum(0);
        parser.End();
        return (name, value);
    }

    internal static bool Condition(JsonElement arguments, References scope)
    {
        if (!arguments.TryGetProperty("condition", out var condition) || condition.ValueKind == JsonValueKind.Null)
            return true;
        if (condition.ValueKind is JsonValueKind.False or JsonValueKind.True) return condition.GetBoolean();
        if (condition.ValueKind is not (JsonValueKind.String or JsonValueKind.Number))
            throw new BatchError("Unsupported condition.");
        string text = condition.ToString();
        if (text.Length == 0) return true;
        var parser = new Expression(text, scope);
        var left = parser.Sum(0);
        foreach (string op in new[] { "==", "!=", "<=", ">=", "<", ">" })
        {
            if (!parser.Match(op)) continue;
            var right = parser.Sum(0);
            parser.End();
            if (op is "==" or "!=") return JsonElement.DeepEquals(left, right) == (op == "==");
            int comparison = (left.ValueKind, right.ValueKind) switch
            {
                (JsonValueKind.Number, JsonValueKind.Number) => Number(left).CompareTo(Number(right)),
                (JsonValueKind.String, JsonValueKind.String) => string.CompareOrdinal(left.GetString(), right.GetString()),
                _ => throw new BatchError("Unsupported condition operands.")
            };
            return op switch { "<" => comparison < 0, ">" => comparison > 0, "<=" => comparison <= 0, _ => comparison >= 0 };
        }
        parser.End();
        if (left.ValueKind is JsonValueKind.True or JsonValueKind.False) return left.GetBoolean();
        if (left.ValueKind == JsonValueKind.Number && decimal.IsInteger(Number(left))) return Number(left) != 0;
        throw new BatchError("Unsupported condition. Use a boolean, integer or comparison.");
    }

    private JsonElement Sum(int depth)
    {
        var value = Product(depth);
        while (true)
        {
            if (Match("+")) value = Numeric(Number(value) + Number(Product(depth)));
            else if (Match("-")) value = Numeric(Number(value) - Number(Product(depth)));
            else return value;
        }
    }

    private JsonElement Product(int depth)
    {
        var value = Atom(depth);
        while (true)
        {
            if (Match("*")) value = Numeric(Number(value) * Number(Atom(depth)));
            else if (Match("/")) value = Numeric(Number(value) / Number(Atom(depth)));
            else if (Match("%"))
            {
                decimal divisor = Number(Atom(depth));
                decimal remainder = Number(value) % divisor;
                if (remainder != 0 && Math.Sign(remainder) != Math.Sign(divisor)) remainder += divisor;
                value = Numeric(remainder);
            }
            else return value;
        }
    }

    private JsonElement Atom(int depth)
    {
        if (depth > 24 || ++_terms > 256) throw new BatchError("Expression is too complex.");
        SkipSpace();
        if (_position == _text.Length) throw Invalid();
        if (Match("("))
        {
            var value = Sum(depth + 1);
            if (!Match(")")) throw Invalid();
            return value;
        }
        if (Match("-")) return Numeric(-Number(Atom(depth + 1)));
        if (Match("+")) return Numeric(Number(Atom(depth + 1)));
        if (_text[_position] == '$') return Scalar(_scope.Operand(_text, ref _position));
        if (_text[_position] == '"') return Quoted();

        string name = Identifier();
        if (name.Length > 0)
        {
            if (_scope.Variables.TryGetValue(name, out var variable)) return variable;
            if (bool.TryParse(name, out bool flag)) return JsonSerializer.SerializeToElement(flag);
            throw new BatchError($"Undefined variable {name}.");
        }
        int start = _position;
        while (_position < _text.Length && (char.IsAsciiDigit(_text[_position]) || _text[_position] == '.')) _position++;
        if (!decimal.TryParse(_text.AsSpan(start, _position - start), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal literal)) throw Invalid();
        return Numeric(literal);
    }

    private JsonElement Quoted()
    {
        int start = _position++;
        while (_position < _text.Length)
        {
            char next = _text[_position++];
            if (next == '\\') _position++;
            else if (next == '"')
            {
                try { return JsonElement.Parse(_text[start.._position]); }
                catch (JsonException) { throw Invalid(); }
            }
        }
        throw Invalid();
    }

    private static JsonElement Scalar(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String) return value;
        string text = value.GetString()!.Trim();
        if (bool.TryParse(text, out bool flag)) return JsonSerializer.SerializeToElement(flag);
        return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal number) ? Numeric(number) : value;
    }

    private string Identifier()
    {
        SkipSpace();
        int start = _position;
        if (start == _text.Length || !char.IsAsciiLetter(_text[start]) && _text[start] != '_') return "";
        while (_position < _text.Length && (char.IsAsciiLetterOrDigit(_text[_position]) || _text[_position] == '_')) _position++;
        if (_position - start > 128) throw new BatchError("Variable names are limited to 128 characters.");
        return _text[start.._position];
    }

    private bool Match(string token)
    {
        SkipSpace();
        if (!_text.AsSpan(_position).StartsWith(token, StringComparison.Ordinal)) return false;
        _position += token.Length;
        return true;
    }

    private void SkipSpace()
    {
        while (_position < _text.Length && char.IsWhiteSpace(_text[_position])) _position++;
    }

    private void End()
    {
        SkipSpace();
        if (_position != _text.Length) throw Invalid();
    }

    private static JsonElement Numeric(decimal number) => JsonSerializer.SerializeToElement(number);

    private static decimal Number(JsonElement item) =>
        item.ValueKind == JsonValueKind.Number && item.TryGetDecimal(out var number) ? number : throw Invalid();

    private static BatchError Invalid() => new("Expected a valid numeric expression, literal or reference.");
}
