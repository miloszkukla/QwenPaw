using System.Globalization;
using System.Text.Json;

namespace QwenPaw.OpenUI;

// Leaves are literal values and named references. Object keys and arguments share source order.
internal sealed record Term(string Kind, Term[] Args, object? Value = null, string[]? Keys = null)
{
    internal string Name => (string)Value!;
    internal bool IsState => Kind == "ref" && Name.StartsWith('$');
    internal Term? At(int index) => index < Args.Length ? Args[index] : null;
    internal void Arity(int minimum, int maximum)
    {
        if (Args.Length < minimum || Args.Length > maximum)
            throw new OpenUiException($"Expected {minimum} to {maximum} arguments for {Kind}.");
    }
}

internal sealed class Syntax(string source)
{
    private readonly Dictionary<string, Term> declarations = new(StringComparer.Ordinal);
    private int index;
    private int nodes;
    private char Current => index < source.Length ? source[index] : '\0';

    internal Dictionary<string, Term> Read()
    {
        SkipWhite();
        while (index < source.Length)
        {
            if (declarations.Count >= 256)
                throw Error("Too many declarations");
            var name = Identifier(allowState: true);
            if (name is "null" or "true" or "false")
                throw Error("Reserved identifier");
            Require('=');
            var expression = ReadTerm(0);
            if (!declarations.TryAdd(name, expression))
                throw Error("Duplicate declaration");
            var newline = SkipWhite();
            if (Take(';'))
                SkipWhite();
            else if (!newline && index < source.Length)
                throw Error("Expected a newline between declarations");
        }

        if (!declarations.ContainsKey("root"))
            throw new OpenUiException("Expected a root declaration.");
        var depths = new Dictionary<Term, int>(ReferenceEqualityComparer.Instance);
        foreach (var term in declarations.Values)
            Depth(term, depths, 0);
        return declarations;
    }

    private int Depth(Term term, Dictionary<Term, int> depths, int depth)
    {
        if (depth > 64)
            throw new OpenUiException("Expression nesting exceeds 64 levels.");
        if (depths.TryGetValue(term, out var cached))
            return cached > 0 ? cached : throw new OpenUiException("Circular reference.");
        depths.Add(term, 0);
        var height = 0;
        if (term.Kind == "ref")
        {
            if (!declarations.TryGetValue(term.Name, out var named))
                throw new OpenUiException("Unknown reference.");
            height = Depth(named, depths, depth + 1);
        }
        foreach (var child in term.Args)
            height = Math.Max(height, Depth(child, depths, depth + 1));
        if (height >= 64)
            throw new OpenUiException("Expression nesting exceeds 64 levels.");
        return depths[term] = height + 1;
    }

    private Term ReadTerm(int depth, int precedence = 0)
    {
        if (depth > 32)
            throw Error("Too much nesting");
        SkipWhite();
        Term term;
        if (Take('('))
        {
            term = ReadTerm(depth + 1);
            Require(')');
        }
        else if (Take('-'))
            term = New("neg", [ReadTerm(depth + 1, 3)]);
        else if (Current == '"')
            term = New("literal", [], ReadString());
        else if (char.IsAsciiDigit(Current))
            term = New("literal", [], ReadNumber());
        else if (Take('['))
            term = List("array", ']', depth);
        else if (Take('{'))
            term = List("object", '}', depth);
        else
        {
            var action = Take('@');
            var name = (action ? "@" : "") + Identifier(allowState: !action);
            var position = index;
            SkipWhite();
            if (Take('('))
            {
                if (!Allowed(name))
                    throw Error("Unsupported component or operation");
                term = List(name, ')', depth);
            }
            else
            {
                index = position;
                term = name switch
                {
                    "null" => New("literal", []),
                    "true" => New("literal", [], true),
                    "false" => New("literal", [], false),
                    _ when !action => New("ref", [], name),
                    _ => throw Error("Expected a call")
                };
            }
        }
        while (true)
        {
            var position = index;
            SkipWhite();
            if (Take('['))
            {
                var key = ReadTerm(depth + 1);
                Require(']');
                term = New("index", [term, key]);
                continue;
            }
            var operation = Current;
            var order = operation switch { '+' or '-' => 1, '*' or '/' or '%' => 2, _ => 0 };
            if (order <= precedence)
            {
                index = position;
                return term;
            }
            index++;
            term = New(operation.ToString(), [term, ReadTerm(depth + 1, order)]);
        }
    }

    private Term List(string kind, char end, int depth)
    {
        List<Term> args = [];
        List<string>? keys = kind == "object" ? [] : null;
        SkipWhite();
        while (!Take(end))
        {
            if (args.Count >= (keys is null ? 256 : 64))
                throw Error("Too many items");
            if (keys is not null)
            {
                var key = Current == '"' ? ReadString() : Identifier();
                if (key.Length is 0 or > 64 || keys.Contains(key) || key is "__proto__" or "constructor" or "prototype")
                    throw Error("Invalid or duplicate key");
                keys.Add(key);
                Require(':');
            }
            args.Add(ReadTerm(depth + 1));
            SkipWhite();
            if (Take(end))
                break;
            Require(',');
            SkipWhite();
        }
        return New(kind, [.. args], keys: keys?.ToArray());
    }

    private Term New(string kind, Term[] args, object? value = null, string[]? keys = null)
    {
        if (++nodes > 4096)
            throw Error("Too many expression nodes");
        return new Term(kind, args, value, keys);
    }

    private string Identifier(bool allowState = false)
    {
        var start = index;
        if (allowState)
            Take('$');
        if (Current != '_' && !char.IsAsciiLetter(Current))
            throw Error("Expected an identifier");
        while (Current == '_' || char.IsAsciiLetterOrDigit(Current))
            index++;
        if (index - start > 64)
            throw Error("Identifier exceeds 64 characters");
        return source[start..index];
    }

    private double ReadNumber()
    {
        var start = index;
        Digits();
        if (Take('.'))
            Digits();
        if (Take('e') || Take('E'))
        {
            if (!Take('-'))
                Take('+');
            Digits();
        }
        if (index - start > 64 || !double.TryParse(source.AsSpan(start, index - start),
            NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            throw Error("Invalid number");
        return Data.Finite(value);
    }

    private void Digits()
    {
        if (!char.IsAsciiDigit(Current))
            throw Error("Expected digits");
        while (char.IsAsciiDigit(Current))
            index++;
    }

    private string ReadString()
    {
        var start = index++;
        while (index < source.Length)
        {
            if (Take('\\'))
            {
                if (index < source.Length)
                    index++;
            }
            else if (Take('"'))
            {
                try
                {
                    return Data.SafeText(JsonSerializer.Deserialize<string>(source.AsSpan(start, index - start))!);
                }
                catch (JsonException)
                {
                    throw Error("Invalid string");
                }
            }
            else
                index++;
        }
        throw Error("Unterminated string");
    }

    private bool Take(char expected)
    {
        if (Current != expected)
            return false;
        index++;
        return true;
    }

    private void Require(char expected)
    {
        SkipWhite();
        if (!Take(expected))
            throw Error($"Expected '{expected}'");
    }

    private bool SkipWhite()
    {
        var newline = false;
        while (index < source.Length)
        {
            if (Current is ' ' or '\t' or '\r' or '\n')
                newline |= source[index++] is '\n' or '\r';
            else if (Current == '/' && index + 1 < source.Length && source[index + 1] == '/')
            {
                while (index < source.Length && Current is not ('\n' or '\r'))
                    index++;
            }
            else
                break;
        }
        return newline;
    }

    private OpenUiException Error(string message) => new($"{message} at character {index + 1}.");

    private static bool Allowed(string name) => name is
        "Stack" or "Row" or "Card" or "Heading" or "Title" or "TextContent" or "Text" or "MarkDownRenderer"
        or "MarkdownRenderer" or "CodeBlock" or "Divider" or "Metric" or "Stat" or "Callout" or "Badge"
        or "Tabs" or "TabItem" or "Form" or "FormControl" or "Input" or "NumberInput" or "TextArea"
        or "Textarea" or "Select" or "RadioGroup" or "CheckboxGroup" or "Switch" or "Checkbox" or "Slider"
        or "DatePicker" or "Option" or "SelectItem" or "Radio" or "RadioItem" or "CheckboxItem"
        or "Button" or "Buttons" or "Action" or "@ToAssistant" or "@Set" or "@Reset"
        or "@Sum" or "@Count" or "@Length" or "@Min" or "@Max" or "@Average" or "@Round"
        or "Table" or "EditableTable" or "TableRow" or "TableColumn" or "Col"
        or "BarChart" or "LineChart" or "AreaChart" or "PieChart" or "DonutChart" or "RadarChart"
        or "ScatterChart" or "HorizontalBarChart" or "Series" or "BarSeries" or "LineSeries"
        or "AreaSeries" or "PieSlice" or "ChartSeries";
}
