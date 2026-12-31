using System.Globalization;

namespace QwenPaw.OpenUI;

// Only fixed scalar operations and flat, bounded local state are supported. Data functions
// never dispatch actions or invoke user-supplied code. Shared references consume budget per use.
internal sealed class Data(Dictionary<string, Term> declarations, Dictionary<string, object?> state)
{
    private int remaining = 20_000;
    private int characters = 262_144;

    internal static Dictionary<string, object?> Initial(Dictionary<string, Term> declarations)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        var data = new Data(declarations, []);
        foreach (var (name, value) in declarations)
        {
            if (!name.StartsWith('$'))
                continue;
            var initial = data.Read(value);
            ValidateState(initial);
            result.Add(name, initial);
        }
        return result;
    }

    internal static void ValidateState(object? value)
    {
        if (value is object?[] items)
        {
            if (items.Length <= 128 && items.All(IsScalar))
                return;
            if (items.Length > 100 || !items.All(IsRow))
                throw new OpenUiException("Expected a flat array or bounded table rows in local state.");
        }
        else if (value is not (null or string or double or bool))
            throw new OpenUiException("Expected a scalar in local state.");

        static bool IsScalar(object? item) => item is null or string or double or bool;

        static bool IsRow(object? row)
        {
            if (row is Dictionary<string, object?> map)
            {
                if (map.Count != 2 || map.GetValueOrDefault("id") is not (string or double))
                    return false;
                row = map.GetValueOrDefault("values");
            }
            return row is object?[] { Length: > 0 and <= 16 } cells && cells.All(IsScalar);
        }
    }

    internal Term Resolve(Term term)
    {
        while (term.Kind == "ref" && !term.IsState)
        {
            Charge();
            term = declarations[term.Name];
        }
        return term;
    }

    internal bool IsList(Term term)
    {
        var resolved = Resolve(term);
        return resolved.Kind == "array" || resolved.IsState && state[resolved.Name] is object?[];
    }

    internal Term[] Items(Term term, int max = 128)
    {
        var list = Resolve(term);
        if (list.IsState && Read(list) is object?[] items && items.Length <= max)
            return items.Select(FromValue).ToArray();
        if (list.Kind != "array" || list.Args.Length > max)
            throw new OpenUiException($"Expected an array of at most {max} items.");
        return list.Args;
    }

    private static Term FromValue(object? value) => value switch
    {
        object?[] items => new Term("array", items.Select(FromValue).ToArray()),
        Dictionary<string, object?> map => new Term("object", map.Values.Select(FromValue).ToArray(), Keys: [.. map.Keys]),
        _ => new Term("literal", [], value)
    };

    internal object? Read(Term term)
    {
        Charge();
        term = Resolve(term);
        switch (term.Kind)
        {
            case "literal":
                if (term.Value is string text)
                    Charge(text.Length);
                return term.Value;
            case "ref":
                if (!state.TryGetValue(term.Name, out var value))
                    throw new OpenUiException("Local state must have independent initial values.");
                Account(value);
                return value;
            case "array":
                return term.Args.Select(Read).ToArray();
            case "object":
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < term.Args.Length; i++)
                {
                    var key = term.Keys![i];
                    Charge(key.Length);
                    map.Add(key, Read(term.Args[i]));
                }
                return map;
            case "index":
                if (Read(term.Args[0]) is not object?[] source || Read(term.Args[1]) is not double keyNumber ||
                    keyNumber < 0 || keyNumber >= source.Length || keyNumber != (int)keyNumber)
                    throw new OpenUiException("Invalid array index.");
                return source[(int)keyNumber];
            case "neg":
                return -Number(Read(term.Args[0]));
            case "+" or "-" or "*" or "/" or "%":
                var left = Read(term.Args[0]);
                var right = Read(term.Args[1]);
                if (term.Kind == "+" && (left is string || right is string))
                {
                    var joined = SafeText(Format(left) + Format(right));
                    Charge(joined.Length);
                    return joined;
                }
                var a = Number(left);
                var b = Number(right);
                return Finite(term.Kind switch
                {
                    "+" => a + b,
                    "-" => a - b,
                    "*" => a * b,
                    "/" => a / b,
                    _ => a % b
                });
            case "@Count" or "@Length" or "@Min" or "@Max" or "@Average" or "@Sum":
                term.Arity(1, 1);
                var sequence = Read(term.Args[0]);
                if (sequence is string s && term.Kind == "@Length")
                    return (double)s.Length;
                if (sequence is not object?[] items)
                    throw new OpenUiException("Expected an array.");
                if (items.Length == 0 && term.Kind is "@Min" or "@Max" or "@Average")
                    throw new OpenUiException("Expected at least one number.");
                return Finite(term.Kind switch
                {
                    "@Count" or "@Length" => items.Length,
                    "@Min" => items.Min(Number),
                    "@Max" => items.Max(Number),
                    "@Average" => items.Average(Number),
                    _ => items.Sum(Number)
                });
            case "@Round":
                term.Arity(1, 2);
                var digits = term.Args.Length == 2 ? Number(Read(term.Args[1])) : 0;
                if (digits < 0 || digits > 10 || digits != (int)digits)
                    throw new OpenUiException("Expected 0 to 10 decimal places.");
                return Math.Round(Number(Read(term.Args[0])), (int)digits, MidpointRounding.AwayFromZero);
            default:
                throw new OpenUiException("Expected a data value.");
        }
    }

    internal string Text(Term term) => Format(Read(term));
    internal string Text(Term? term, string fallback) => term is null ? fallback : Text(term);
    internal double Number(Term term) => Number(Read(term));

    internal static string Format(object? value) => value switch
    {
        null => "",
        string text => text,
        double number => number.ToString("G", CultureInfo.InvariantCulture),
        bool flag => flag ? "true" : "false",
        _ => throw new OpenUiException("Expected plain text or a scalar value.")
    };

    internal static double Number(object? value) =>
        value is double number ? number : throw new OpenUiException("Expected a number.");

    internal static double Finite(double value) => double.IsFinite(value) && Math.Abs(value) <= 1e15
        ? value : throw new OpenUiException("Number exceeds the permitted range.");

    internal static string SafeText(string value, int max = 8192)
    {
        if (value is null || value.Length > max)
            throw new OpenUiException($"Expected up to {max} characters.");
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (char.IsSurrogatePair(value, i))
            {
                i++;
                continue;
            }
            if (char.IsSurrogate(c) || (char.IsControl(c) && c is not ('\n' or '\r' or '\t'))
                || c is >= '\u202A' and <= '\u202E' or >= '\u2066' and <= '\u2069')
                throw new OpenUiException("Invalid control or Unicode character.");
        }
        return value;
    }

    internal void Account(object? value)
    {
        Charge(value is string text ? text.Length : 0);
        if (value is object?[] items)
            foreach (var item in items)
                Account(item);
        if (value is Dictionary<string, object?> map)
            foreach (var item in map.Values)
                Account(item);
    }

    private void Charge(int length = 0)
    {
        if (--remaining < 0 || (characters -= length) < 0)
            throw new OpenUiException("OpenUI content exceeds the expansion budget.");
    }
}
