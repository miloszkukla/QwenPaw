namespace QwenPaw.OpenUI;

/// <summary>Parses one complete OpenUI answer block without invoking host services.</summary>
public static class OpenUiParser
{
    public const int MaximumSourceLength = 65_536;
    public const int MaximumBlocks = 16;

    /// <summary>A compact opt-in capability prompt for the native renderer.</summary>
    public const string Instructions = """
        For an interactive answer you may include an independent, complete ```openui-lang fence.
        Use plain Markdown for other content. Never invent data. Each fence needs a root assignment.
        Use named expressions, double-quoted JSON strings, arrays, objects and local $state.
        References may precede definitions. Example of a complete fence body:
        root = Stack([control, total, next])
        $seeds = [5]
        control = Slider("seeds", "continuous", 1, 20, 1, [5], "Seeds", {}, $seeds)
        total = TextContent("Total Runs: " + ($seeds[0] * 7))
        next = Button("Continue", Action([@ToAssistant("Use " + $seeds[0] + " seeds")]))
        Other components include Heading("Title"), Card([children]), Row([children]),
        Tabs([TabItem("id", "Label", [children])]), Table(["A", "B"], [[1, 2]]),
        BarChart(["A", "B"], [Series("Count", [1, 2])]), LineChart, AreaChart and PieChart.
        Use Form(name, buttons, fields) with submit buttons in the second argument. For example:
        root = Form("registration", Buttons([Button("Submit", @ToAssistant("Register"))]), [field])
        field = FormControl("Name", Input("name", "Your name"), true)
        Fields include Input, TextArea, NumberInput, DatePicker, Checkbox, Switch,
        Select("id", [Option("value", "Label")]) and RadioGroup. No passwords or secrets.
        @ToAssistant(message, optionalContext) prepares a visible draft, including the optional
        context and enclosing form fields as JSON. The user decides whether to send it.
        No code, URLs, network, automatic actions or other external commands.
        """;

    public static OpenUiDocument Parse(string source)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > MaximumSourceLength)
            throw new OpenUiException("Expected 1 to 65,536 characters of OpenUI.");
        Data.SafeText(source, MaximumSourceLength);
        return new OpenUiDocument(new Syntax(source).Read());
    }

    public static bool TryParse(string source,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out OpenUiDocument? document, out string? error)
    {
        try
        {
            document = Parse(source);
            error = null;
            return true;
        }
        catch (OpenUiException exception)
        {
            document = null;
            error = exception.Message;
            return false;
        }
    }

    /// <summary>
    /// Extracts top-level fenced answer blocks only. Other languages, examples inside a larger
    /// code fence, unclosed fences and oversized inputs remain ordinary Markdown.
    /// </summary>
    public static IReadOnlyList<OpenUiSegment> SplitMarkdown(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        if (markdown.Length > 1_048_576)
            return [new(false, markdown)];

        var segments = new List<OpenUiSegment>();
        var next = 0;
        var start = 0;
        var opening = 0;
        var body = 0;
        var width = 0;
        var count = 0;
        var marker = '\0';
        var active = false;
        while (next < markdown.Length && count < MaximumBlocks)
        {
            var offset = next;
            var end = markdown.IndexOf('\n', offset);
            next = end < 0 ? markdown.Length : end + 1;
            var line = markdown.AsSpan(offset, (end < 0 ? markdown.Length : end) - offset).TrimEnd('\r');
            var content = line.TrimStart(' ');
            if (line.Length - content.Length > 3 || content.IsEmpty || content[0] is not ('`' or '~'))
                continue;
            var after = content.TrimStart(content[0]);
            var length = content.Length - after.Length;
            if (length < 3)
                continue;
            if (width == 0)
            {
                if (content[0] == '`' && after.Contains('`'))
                    continue;
                opening = offset;
                body = next;
                marker = content[0];
                width = length;
                active = after.Trim(" \t").SequenceEqual("openui-lang");
            }
            else if (content[0] == marker && length >= width && after.Trim(" \t").IsEmpty)
            {
                if (active && offset - body <= MaximumSourceLength)
                {
                    if (start < opening)
                        segments.Add(new(false, markdown[start..opening]));
                    segments.Add(new(true, markdown[body..offset]));
                    count++;
                    start = next;
                }
                width = 0;
            }
        }
        if (start < markdown.Length)
            segments.Add(new(false, markdown[start..]));
        return segments.AsReadOnly();
    }
}
