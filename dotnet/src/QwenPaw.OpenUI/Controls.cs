using System.Globalization;

namespace QwenPaw.OpenUI;

internal sealed partial class Frame
{
    private static bool IsField(string kind) => kind is
        "Input" or "TextArea" or "Textarea" or "NumberInput" or "DatePicker" or "Select" or "RadioGroup"
        or "CheckboxGroup" or "Switch" or "Checkbox" or "Slider";

    private OpenUiNode Control(Term term, string id, string? form, string? label, bool required)
    {
        term.Arity(1, 10);
        var name = Name(term.Args[0]);
        if (form is not null && !formNames.Add((form, name)))
            throw new OpenUiException("Duplicate field name within one form.");
        var kind = term.Kind switch
        {
            "Textarea" or "TextArea" => OpenUiKind.TextArea,
            "NumberInput" => OpenUiKind.Number,
            "DatePicker" => OpenUiKind.Date,
            "Select" => OpenUiKind.Select,
            "RadioGroup" => OpenUiKind.Radio,
            "CheckboxGroup" => OpenUiKind.Checkboxes,
            "Switch" => OpenUiKind.Switch,
            "Checkbox" => OpenUiKind.Checkbox,
            "Slider" => OpenUiKind.Slider,
            _ => OpenUiKind.Input
        };
        var args = term.Args.Skip(1).ToList();
        var binding = args.Count > 0 && args[^1].IsState ? args[^1] : null;
        if (binding is not null)
            args.RemoveAt(args.Count - 1);
        var settings = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (args.Count > 0 && data.Resolve(args[^1]).Kind == "object")
        {
            settings = (Dictionary<string, object?>)data.Read(args[^1])!;
            args.RemoveAt(args.Count - 1);
        }
        var disabled = Flag(settings, "disabled");
        required |= Flag(settings, "required");
        var placeholder = "";
        var min = -1e12;
        var max = 1e12;
        var step = 0d;
        object? initial = "";
        IReadOnlyList<OpenUiChoice> options = [];
        switch (kind)
        {
            case OpenUiKind.Slider:
                if (args.Count > 0 && data.Read(args[0]) is "continuous" or "discrete")
                    args.RemoveAt(0);
                if (args.Count is < 2 or > 5)
                    throw new OpenUiException("Expected slider bounds, step, initial value and label.");
                min = data.Number(args[0]);
                max = data.Number(args[1]);
                step = args.Count > 2 ? data.Number(args[2]) : 1;
                initial = args.Count > 3 ? data.Read(args[3]) : min;
                if (args.Count > 4)
                    label ??= data.Text(args[4]);
                break;
            case OpenUiKind.Number:
                if (args.Count > 0 && data.Read(args[0]) is string hint)
                {
                    placeholder = hint;
                    args.RemoveAt(0);
                }
                if (args.Count > 4)
                    throw new OpenUiException("Too many number input arguments.");
                if (args.Count > 0)
                    initial = data.Read(args[0]);
                if (args.Count > 1)
                    min = data.Number(args[1]);
                if (args.Count > 2)
                    max = data.Number(args[2]);
                if (args.Count > 3)
                    step = data.Number(args[3]);
                break;
            case OpenUiKind.Select or OpenUiKind.Radio or OpenUiKind.Checkboxes:
                if (args.Count > 0 && !data.IsList(args[0]))
                {
                    placeholder = data.Text(args[0]);
                    args.RemoveAt(0);
                }
                if (args.Count is < 1 or > 2)
                    throw new OpenUiException("Expected a list of choices.");
                options = Choices(args[0]);
                if (args.Count > 1)
                    initial = data.Read(args[1]);
                else if (kind == OpenUiKind.Checkboxes)
                    initial = Array.Empty<object?>();
                break;
            case OpenUiKind.Switch or OpenUiKind.Checkbox:
                if (args.Count > 0 && data.Read(args[0]) is string checkLabel)
                {
                    label ??= checkLabel;
                    args.RemoveAt(0);
                }
                if (args.Count > 1)
                    throw new OpenUiException("Unexpected switch or checkbox arguments.");
                initial = args.Count == 1 ? data.Read(args[0]) : false;
                break;
            default:
                if (args.Count > 3)
                    throw new OpenUiException("Too many input arguments.");
                placeholder = args.Count == 0 ? "" : data.Text(args[0]);
                if (args.Count > 1)
                {
                    var type = data.Text(args[1]);
                    if (kind == OpenUiKind.Input)
                    {
                        if (type is not ("text" or "email" or "tel" or "number" or "date" or "search"))
                            throw new OpenUiException("Unsupported input type.");
                        if (type == "number")
                            kind = OpenUiKind.Number;
                        else if (type == "date")
                            kind = OpenUiKind.Date;
                    }
                    else
                        initial = type;
                }
                if (args.Count > 2)
                    initial = data.Read(args[2]);
                break;
        }
        if (settings.TryGetValue("type", out var inputType) && inputType is not ("text" or "email" or "tel" or "search"))
            throw new OpenUiException("Unsupported field type.");
        if (settings.TryGetValue("min", out var low))
            min = Data.Number(low);
        if (settings.TryGetValue("max", out var high))
            max = Data.Number(high);
        if (settings.TryGetValue("step", out var increment))
            step = Data.Number(increment);
        if (min >= max || step < 0 || (kind == OpenUiKind.Slider &&
            (step <= 0 || step > max - min || (max - min) / step > 1_000_000)))
            throw new OpenUiException("Invalid control bounds or step.");
        if (settings.TryGetValue("defaultValue", out var fallback))
            initial = fallback;
        var value = binding is null ? edited.GetValueOrDefault(id, initial) : data.Read(binding);
        data.Account(value);
        var array = kind == OpenUiKind.Slider && value is object?[];
        if (array)
            value = value is object?[] { Length: 1 } single ? single[0] :
                throw new OpenUiException("Only a single slider handle is supported.");

        var node = new OpenUiNode
        {
            Id = id, Name = name, Kind = kind, Label = label ?? name, Placeholder = placeholder,
            Required = required, Disabled = disabled, Min = min, Max = max, Step = step, Options = options
        };
        node = Populate(node, value);
        Fields.Add(id, new Field(node, form, binding?.Name, value, array));
        return node;
    }

    private IReadOnlyList<OpenUiChoice> Choices(Term term)
    {
        var items = data.Items(term, 64);
        var options = new List<OpenUiChoice>();
        foreach (var item in items.Select(data.Resolve))
        {
            string key;
            string label;
            if (item.Kind is "Option" or "SelectItem" or "Radio" or "RadioItem" or "CheckboxItem" or "Checkbox")
            {
                item.Arity(1, 2);
                key = data.Text(item.Args[0]);
                label = data.Text(item.At(1), key);
            }
            else if (data.Read(item) is Dictionary<string, object?> map)
            {
                key = Data.Format(map.GetValueOrDefault("value"));
                label = Data.Format(map.GetValueOrDefault("label", key));
            }
            else
                label = key = data.Text(item);
            if (string.IsNullOrWhiteSpace(key) || key.Length > 256 || string.IsNullOrWhiteSpace(label) ||
                options.Any(o => o.Value == key))
                throw new OpenUiException("Invalid or duplicate choice.");
            options.Add(new(key, label));
        }
        if (options.Count == 0)
            throw new OpenUiException("Expected at least one choice.");
        return options.AsReadOnly();
    }

    private static OpenUiNode Populate(OpenUiNode node, object? value)
    {
        switch (node.Kind)
        {
            case OpenUiKind.Checkboxes:
                if (value is not object?[] list || list.Length > node.Options.Count)
                    throw new OpenUiException("Expected a list of selected values.");
                var selected = list.Select(Data.Format).ToList();
                if (selected.Distinct(StringComparer.Ordinal).Count() != selected.Count ||
                    selected.Any(key => node.Options.All(o => o.Value != key)))
                    throw new OpenUiException("Invalid checkbox selection.");
                return node with { Selected = selected.AsReadOnly() };
            case OpenUiKind.Select or OpenUiKind.Radio:
                var choice = Data.Format(value);
                if (choice.Length > 0 && node.Options.All(o => o.Value != choice))
                    throw new OpenUiException("Unknown choice.");
                return node with
                {
                    Value = choice, Selected = choice == "" ? [] : Array.AsReadOnly(new[] { choice })
                };
            case OpenUiKind.Switch or OpenUiKind.Checkbox:
                if (value is not bool)
                    throw new OpenUiException("Expected a true or false value.");
                break;
            case OpenUiKind.Number when value is null or "":
                return node;
            case OpenUiKind.Number or OpenUiKind.Slider:
                var number = Data.Finite(Data.Number(value));
                if (number < node.Min || number > node.Max)
                    throw new OpenUiException("Value is outside the permitted range.");
                if (node.Step > 0)
                {
                    var ticks = (number - node.Min) / node.Step;
                    if (!double.IsFinite(ticks) || Math.Abs(ticks - Math.Round(ticks)) > 1e-7)
                        throw new OpenUiException("Value is off the permitted step.");
                }
                break;
            case OpenUiKind.Date:
                if (value is not (null or "") && !DateOnly.TryParseExact(Data.Format(value), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    throw new OpenUiException("Expected a date in YYYY-MM-DD format.");
                break;
            default:
                if (value is not (null or string))
                    throw new OpenUiException("Expected a text value.");
                break;
        }
        return node with { Value = Data.SafeText(Data.Format(value), 4096) };
    }
}
