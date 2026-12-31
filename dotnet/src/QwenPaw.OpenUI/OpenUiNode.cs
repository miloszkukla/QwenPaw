namespace QwenPaw.OpenUI;

/// <summary>A failure in the declarative input or a rejected local interaction.</summary>
public sealed class OpenUiException(string message) : FormatException(message);

public enum OpenUiKind
{
    Stack, Row, Card, Heading, Text, Code, Divider, Metric, Callout, Tabs, Tab, Form,
    Input, Number, TextArea, Select, Radio, Checkboxes, Switch, Checkbox, Slider, Date,
    Button, Table, Chart
}

/// <summary>Text is the fence body or unchanged surrounding Markdown.</summary>
public sealed record OpenUiSegment(bool IsOpenUi, string Text);

public sealed record OpenUiChoice(string Value, string Label);

public sealed record OpenUiSeries(string Name, IReadOnlyList<double> Values);

/// <summary>
/// A snapshot of one occurrence in the display tree. IDs identify occurrences within this
/// document, including when a named component is reused. All strings are inert display text.
/// </summary>
public sealed record OpenUiNode
{
    public required string Id { get; init; }
    public required OpenUiKind Kind { get; init; }
    public string Name { get; init; } = "";
    public string Label { get; init; } = "";
    public string Text { get; init; } = "";
    public string Value { get; init; } = "";
    public string Placeholder { get; init; } = "";
    public bool Required { get; init; }
    public bool Disabled { get; init; }
    public double Min { get; init; }
    public double Max { get; init; }
    public double Step { get; init; }
    public bool Checked => Value == "true";
    public double Number => double.TryParse(Value, System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
    public IReadOnlyList<OpenUiNode> Children { get; init; } = [];
    public IReadOnlyList<OpenUiChoice> Options { get; init; } = [];
    public IReadOnlyList<string> Selected { get; init; } = [];
    public bool Editable { get; init; }
    public IReadOnlyList<string> ColumnTypes { get; init; } = [];
    public IReadOnlyList<string> Columns { get; init; } = [];
    public IReadOnlyList<IReadOnlyList<string>> Rows { get; init; } = [];
    public string ChartType { get; init; } = "";
    public IReadOnlyList<string> Categories { get; init; } = [];
    public IReadOnlyList<OpenUiSeries> Series { get; init; } = [];
}
