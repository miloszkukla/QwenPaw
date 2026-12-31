namespace QwenPaw.OpenUI;

internal sealed record Field(OpenUiNode Node, string? Form, string? Binding, object? Value, bool IsArray);
internal sealed record Activation(Term[] Steps, string? Form, bool Disabled);

// A render pass builds the tree and interaction lookup tables together. A failed pass is
// discarded, so a partially valid update cannot leave stale IDs or mutate the previous tree.
internal sealed partial class Frame
{
    internal OpenUiNode Root { get; }
    internal Dictionary<string, Field> Fields { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Activation> Buttons { get; } = new(StringComparer.Ordinal);
    private readonly Data data;
    private readonly Dictionary<string, object?> edited;
    private readonly HashSet<(string, string)> formNames = [];
    private int count;

    internal Frame(Dictionary<string, Term> declarations, Dictionary<string, object?> state,
        Dictionary<string, object?> edited)
    {
        this.edited = edited;
        data = new Data(declarations, state);
        Root = Build(declarations["root"], "root", null);
    }

    private OpenUiNode Build(Term raw, string id, string? form, string? label = null, bool required = false)
    {
        if (++count > 256)
            throw new OpenUiException("Too many rendered components.");
        var term = data.Resolve(raw);
        var args = term.Args;
        OpenUiNode Node(OpenUiKind kind) => new() { Id = id, Kind = kind };
        if (label is not null && !IsField(term.Kind))
            throw new OpenUiException("A form label must reference one input control.");
        switch (term.Kind)
        {
            case "Stack" or "Row" or "Card" or "Buttons" or "Tabs":
                term.Arity(1, 2);
                var kind = term.Kind switch
                {
                    "Row" or "Buttons" => OpenUiKind.Row,
                    "Card" => OpenUiKind.Card,
                    "Tabs" => OpenUiKind.Tabs,
                    _ => OpenUiKind.Stack
                };
                var titled = term.Kind == "Card" && data.Resolve(args[0]).Kind != "array";
                if (titled)
                    term.Arity(2, 2);
                var children = Children(args[titled ? 1 : 0], id, form);
                if (term.Kind == "Tabs" && (children.Count is 0 or > 16 ||
                    children.Any(n => n.Kind != OpenUiKind.Tab) ||
                    children.Select(n => n.Name).Distinct(StringComparer.Ordinal).Count() != children.Count))
                    throw new OpenUiException("Tabs require 1 to 16 distinct tab items.");
                if (term.Kind == "Buttons" && children.Any(n => n.Kind != OpenUiKind.Button))
                    throw new OpenUiException("Expected a group of buttons.");
                return Node(kind) with { Children = children, Label = titled ? data.Text(args[0]) : "" };
            case "TabItem":
                term.Arity(3, 3);
                return Node(OpenUiKind.Tab) with
                {
                    Name = Name(args[0]), Label = data.Text(args[1]), Children = Children(args[2], id, form)
                };
            case "TextContent" or "Text" or "MarkDownRenderer" or "MarkdownRenderer" or "Badge" or "Heading" or "Title":
                term.Arity(1, 3);
                var textKind = term.Kind is "Heading" or "Title" ? OpenUiKind.Heading : OpenUiKind.Text;
                return Node(textKind) with { Text = data.Text(args[0]) };
            case "CodeBlock":
                term.Arity(1, 2);
                return Node(OpenUiKind.Code) with
                {
                    Label = args.Length == 2 ? data.Text(args[0]) : "", Text = data.Text(args[^1])
                };
            case "Divider":
                term.Arity(0, 1);
                return Node(OpenUiKind.Divider) with { Label = data.Text(term.At(0), "") };
            case "Metric" or "Stat" or "Callout":
                term.Arity(1, 3);
                var body = data.Text(args.Length == 1 ? args[0] : args[1]);
                return Node(term.Kind == "Callout" ? OpenUiKind.Callout : OpenUiKind.Metric) with
                {
                    Label = args.Length > 1 ? data.Text(args[0]) : "", Text = body, Value = body
                };
            case "Form":
                term.Arity(3, 3);
                if (form is not null)
                    throw new OpenUiException("A form cannot contain another form.");
                var fields = Children(args[2], id, id).ToList();
                var buttons = data.Resolve(args[1]);
                if (buttons.Kind is not ("Buttons" or "Button"))
                    throw new OpenUiException("The second Form argument must be a button group.");
                fields.Add(Build(buttons, id + "/buttons", id));
                return Node(OpenUiKind.Form) with { Name = Name(args[0]), Children = fields.AsReadOnly() };
            case "FormControl":
                term.Arity(2, 4);
                var mandatory = args.Length > 2 && data.Read(args[2]) is true;
                return Build(args[1], id, form, data.Text(args[0]), mandatory);
            case "Button":
                return Button(term, id, form);
            case "EditableTable":
                return EditableTable(term, id, form);
            case "Table":
                return Table(term, id);
            case "BarChart" or "LineChart" or "AreaChart" or "PieChart" or "DonutChart"
                or "RadarChart" or "ScatterChart" or "HorizontalBarChart":
                return Chart(term, id);
            default:
                if (IsField(term.Kind))
                    return Control(term, id, form, label, required);
                throw new OpenUiException("Expected a supported display component.");
        }
    }

    private IReadOnlyList<OpenUiNode> Children(Term term, string id, string? form)
    {
        var items = data.Items(term);
        var nodes = new List<OpenUiNode>(items.Length);
        for (var i = 0; i < items.Length; i++)
            nodes.Add(Build(items[i], $"{id}/{i}", form));
        return nodes.AsReadOnly();
    }

    private string Name(Term term)
    {
        var result = data.Text(term);
        if (string.IsNullOrWhiteSpace(result) || result.Length > 64 || result.Any(char.IsControl) ||
            result is "__proto__" or "constructor" or "prototype")
            throw new OpenUiException("Invalid control name.");
        return result;
    }

    private OpenUiNode Button(Term term, string id, string? form)
    {
        term.Arity(2, 4);
        var action = data.Resolve(term.Args[1]);
        Term[] steps;
        if (action.Kind == "Action")
        {
            action.Arity(1, 1);
            steps = data.Items(action.Args[0], 8).Select(data.Resolve).ToArray();
        }
        else
            steps = [action];
        if (steps.Length == 0)
            throw new OpenUiException("A button requires an action.");
        foreach (var step in steps)
        {
            switch (step.Kind)
            {
                case "@ToAssistant":
                    step.Arity(1, 2);
                    data.Text(step.Args[0]);
                    if (step.Args.Length == 2)
                        data.Read(step.Args[1]);
                    break;
                case "@Set" or "@Reset":
                    if (step.Kind == "@Set")
                    {
                        step.Arity(2, 2);
                        Data.ValidateState(data.Read(step.Args[1]));
                    }
                    else
                        step.Arity(0, 1);
                    if (step.Args.Length > 0 && !step.Args[0].IsState)
                        throw new OpenUiException("The target must be a local state variable.");
                    break;
                default:
                    throw new OpenUiException("Unsupported button action.");
            }
        }
        var disabled = false;
        foreach (var style in term.Args.Skip(2))
        {
            if (data.Read(style) is Dictionary<string, object?> settings)
                disabled |= Flag(settings, "disabled");
        }
        var label = data.Text(term.Args[0]);
        if (string.IsNullOrWhiteSpace(label))
            throw new OpenUiException("A button requires a visible label.");
        Buttons.Add(id, new(steps, form, disabled));
        return new OpenUiNode { Id = id, Kind = OpenUiKind.Button, Label = label, Text = label, Disabled = disabled };
    }

    private static bool Flag(Dictionary<string, object?> options, string name) =>
        options.TryGetValue(name, out var value)
            ? value is bool flag ? flag : throw new OpenUiException($"Expected a Boolean {name} option.")
            : false;
}
