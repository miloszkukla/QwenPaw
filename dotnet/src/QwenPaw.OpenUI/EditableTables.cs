using System.Globalization;

namespace QwenPaw.OpenUI;

internal sealed partial class Frame
{
    private OpenUiNode EditableTable(Term term, string id, string? form)
    {
        term.Arity(3, 5);
        var name = Name(term.Args[0]);
        if (form is not null && !formNames.Add((form, name)))
            throw new OpenUiException("Duplicate field name within one form.");

        var headers = new List<string>();
        var columnTypes = new List<string>();
        var choices = new List<HashSet<string>?>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in data.Items(term.Args[1], 16))
        {
            if (data.Read(column) is not Dictionary<string, object?> map)
                throw new OpenUiException("Expected an editable column definition.");
            var key = Data.Format(map.GetValueOrDefault("key"));
            var header = Data.Format(map.GetValueOrDefault("header") ?? key);
            if (string.IsNullOrWhiteSpace(key) || key.Length > 64 || !keys.Add(key)
                || string.IsNullOrWhiteSpace(header) || header.Length > 256)
                throw new OpenUiException("Invalid or duplicate editable column key or header.");
            if (Flag(map, "readOnly") || Flag(map, "disabled") || map.GetValueOrDefault("editable") is false)
                throw new OpenUiException("Mixed read-only and editable columns are unsupported.");
            var type = Data.Format(map.GetValueOrDefault("type") ?? "text") switch
            {
                "text" or "string" => "text",
                "url" => "url",
                "number" => "number",
                "date" => "date",
                "boolean" or "checkbox" => "boolean",
                "select" => "select",
                _ => throw new OpenUiException("Unsupported editable column type.")
            };
            HashSet<string>? allowed = null;
            if (type == "select")
            {
                if (map.GetValueOrDefault("options") is not object?[] { Length: > 0 and <= 64 } items)
                    throw new OpenUiException("A select column requires choices.");
                allowed = new(StringComparer.Ordinal);
                foreach (var item in items)
                {
                    var value = Data.Format(item is Dictionary<string, object?> option
                        ? option.GetValueOrDefault("value") : item);
                    if (string.IsNullOrWhiteSpace(value) || value.Length > 256 || !allowed.Add(value))
                        throw new OpenUiException("Invalid or duplicate cell choice.");
                }
            }
            headers.Add(header);
            columnTypes.Add(type);
            choices.Add(allowed);
        }
        if (headers.Count == 0)
            throw new OpenUiException("An editable table must have at least one column.");
        var binding = term.Args[^1].IsState ? term.Args[^1] : term.Args[2].IsState ? term.Args[2] : null;
        var disabled = false;
        foreach (var option in term.Args.Skip(3))
        {
            if (option == binding)
                continue;
            if (data.Read(option) is not Dictionary<string, object?> settings)
                throw new OpenUiException("Invalid editable table options.");
            disabled |= Flag(settings, "disabled") || Flag(settings, "readOnly");
        }
        var values = binding is null && edited.TryGetValue(id, out var existing)
            ? existing : data.Read(binding ?? term.Args[2]);
        data.Account(values);
        Data.ValidateState(values);
        if (values is not object?[] { Length: <= 100 } rows)
            throw new OpenUiException("Expected at most 100 editable rows.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var rendered = new List<IReadOnlyList<string>>();
        foreach (var row in rows)
        {
            var raw = row;
            if (row is Dictionary<string, object?> descriptor)
            {
                var key = Data.Format(descriptor.GetValueOrDefault("id"));
                if (string.IsNullOrWhiteSpace(key) || key.Length > 64 || !ids.Add(key))
                    throw new OpenUiException("Invalid or duplicate row ID.");
                raw = descriptor.GetValueOrDefault("values");
            }
            if (raw is not object?[] cells || cells.Length != headers.Count)
                throw new OpenUiException("Mismatched editable row length.");
            var visible = new List<string>();
            for (var i = 0; i < cells.Length; i++)
            {
                var value = Data.SafeText(Data.Format(cells[i]), 2048);
                var converted = CellValue(columnTypes[i], value);
                if (choices[i] is { } allowed && !allowed.Contains(value))
                    throw new OpenUiException("Unknown editable cell choice.");
                visible.Add(Data.Format(converted));
            }
            rendered.Add(visible.AsReadOnly());
        }
        var node = new OpenUiNode
        {
            Id = id, Name = name, Kind = OpenUiKind.Table, Editable = !disabled, Disabled = disabled,
            Columns = headers.AsReadOnly(), ColumnTypes = columnTypes.AsReadOnly(), Rows = rendered.AsReadOnly()
        };
        Fields.Add(id, new Field(node, form, binding?.Name, rows, false));
        return node;
    }

    internal static object CellValue(string type, string text)
    {
        switch (type)
        {
            case "number":
                if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    throw new OpenUiException("Expected a numeric cell.");
                return Data.Finite(number);
            case "boolean":
                if (!bool.TryParse(text, out var flag))
                    throw new OpenUiException("Expected true or false in the cell.");
                return flag;
            case "date":
                if (text.Length != 0 && !DateOnly.TryParseExact(text, "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw new OpenUiException("Expected a date in YYYY-MM-DD format.");
                return text;
            default:
                return text;
        }
    }
}
