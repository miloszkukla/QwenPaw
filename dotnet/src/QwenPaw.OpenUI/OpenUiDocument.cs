using System.Globalization;
using System.Text;
using System.Text.Json;

namespace QwenPaw.OpenUI;

/// <summary>
/// One block's local session. Use on one UI thread. Successful changes replace the immutable
/// Root snapshot. Validation failures leave the previous snapshot and all field values intact.
/// </summary>
public sealed class OpenUiDocument
{
    private static readonly JsonSerializerOptions DraftOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public const int MaximumDraftLength = 16_384;
    private readonly Dictionary<string, Term> declarations;
    private readonly Dictionary<string, object?> initial;
    private Dictionary<string, object?> state;
    private Dictionary<string, object?> edits = [];
    private Frame frame;

    internal OpenUiDocument(Dictionary<string, Term> declarations)
    {
        this.declarations = declarations;
        initial = Data.Initial(declarations);
        state = new(initial);
        frame = new Frame(declarations, state, edits);
    }

    public OpenUiNode Root => frame.Root;

    public void SetValue(string id, string value)
    {
        var field = Find(id);
        Data.SafeText(value, 4096);
        switch (field.Node.Kind)
        {
            case OpenUiKind.Number when value.Length == 0:
                Change(field, "");
                break;
            case OpenUiKind.Number or OpenUiKind.Slider:
                if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    throw new OpenUiException("Expected a decimal number.");
                SetNumber(id, number);
                break;
            case OpenUiKind.Switch or OpenUiKind.Checkbox:
                if (!bool.TryParse(value, out var flag))
                    throw new OpenUiException("Expected true or false.");
                SetChecked(id, flag);
                break;
            case OpenUiKind.Table:
                throw new OpenUiException("Use SetCell to change an editable table.");
            case OpenUiKind.Checkboxes:
                throw new OpenUiException("Use SetValues to change a checkbox group.");
            default:
                Change(field, value);
                break;
        }
    }

    /// <summary>Updates one zero-based cell of an explicit EditableTable.</summary>
    public void SetCell(string id, int row, int column, string value)
    {
        var field = Find(id);
        var node = field.Node;
        if (!node.Editable || row < 0 || column < 0 || row >= node.Rows.Count || column >= node.Columns.Count)
            throw new OpenUiException("Expected a valid editable cell.");
        var replacement = Frame.CellValue(node.ColumnTypes[column], Data.SafeText(value, 2048));
        var rows = ((object?[])field.Value!).ToArray();
        var original = rows[row] as Dictionary<string, object?>;
        var cells = ((object?[])(original is null ? rows[row]! : original["values"]!)).ToArray();
        cells[column] = replacement;
        rows[row] = original is null ? cells : new Dictionary<string, object?>(original) { ["values"] = cells };
        Change(field, rows);
    }

    public void SetValues(string id, IEnumerable<string> values)
    {
        var field = Find(id);
        if (field.Node.Kind != OpenUiKind.Checkboxes || values is null)
            throw new OpenUiException("Expected a checkbox group and a list of selections.");
        var selected = new List<object?>();
        foreach (var value in values)
        {
            if (selected.Count >= field.Node.Options.Count)
                throw new OpenUiException("Too many selections.");
            selected.Add(Data.SafeText(value, 256));
        }
        Change(field, selected.ToArray());
    }

    public void SetNumber(string id, double value)
    {
        var field = Find(id);
        if (field.Node.Kind is not (OpenUiKind.Number or OpenUiKind.Slider))
            throw new OpenUiException("Expected a numeric field.");
        Change(field, Data.Finite(value));
    }

    public void SetChecked(string id, bool value)
    {
        var field = Find(id);
        if (field.Node.Kind is not (OpenUiKind.Switch or OpenUiKind.Checkbox))
            throw new OpenUiException("Expected a switch or checkbox.");
        Change(field, value);
    }

    private Field Find(string id)
    {
        if (id is null || !frame.Fields.TryGetValue(id, out var field) || field.Node.Disabled)
            throw new OpenUiException("Unknown or disabled input.");
        return field;
    }

    private void Change(Field field, object? value)
    {
        var next = new Dictionary<string, object?>(state);
        var changes = new Dictionary<string, object?>(edits);
        if (field.IsArray)
            value = new object?[] { value };
        if (field.Binding is null)
            changes[field.Node.Id] = value;
        else
            next[field.Binding] = value;
        Publish(next, changes, new Frame(declarations, next, changes));
    }

    public void Reset()
    {
        var next = new Dictionary<string, object?>(initial);
        Publish(next, [], new Frame(declarations, next, []));
    }

    /// <summary>
    /// Invoke only for a deliberate user gesture. Returns a plain, visible, editable draft or
    /// null for a local-only action. This library never submits a message or calls a host API.
    /// </summary>
    public string? Activate(string id)
    {
        if (id is null || !frame.Buttons.TryGetValue(id, out var action) || action.Disabled)
            throw new OpenUiException("Unknown or disabled button.");
        var next = new Dictionary<string, object?>(state);
        var changes = new Dictionary<string, object?>(edits);
        var current = frame;
        var draft = new StringBuilder();
        var data = new Data(declarations, next);
        foreach (var step in action.Steps)
        {
            switch (step.Kind)
            {
                case "@ToAssistant":
                    var message = data.Text(step.Args[0]).Trim();
                    if (message.Length == 0)
                        throw new OpenUiException("An assistant draft needs a message.");
                    if (draft.Length > 0)
                        draft.Append("\n\n");
                    draft.Append(message);
                    var payload = new Dictionary<string, object?>();
                    if (step.Args.Length == 2)
                        payload.Add("context", data.Read(step.Args[1]));
                    if (action.Form is not null)
                        payload.Add("form", Collect(current, action.Form));
                    if (payload.Count > 0)
                    {
                        var budget = MaximumDraftLength;
                        Measure(payload, 0, ref budget);
                        draft.Append("\n\n").Append(JsonSerializer.Serialize(payload, DraftOptions));
                    }
                    if (draft.Length > MaximumDraftLength)
                        throw new OpenUiException("Draft exceeds the size limit.");
                    break;
                case "@Set":
                    var value = data.Read(step.Args[1]);
                    Data.ValidateState(value);
                    next[step.Args[0].Name] = value;
                    current = new Frame(declarations, next, changes);
                    break;
                case "@Reset":
                    if (step.Args.Length == 0)
                    {
                        foreach (var pair in initial)
                            next[pair.Key] = pair.Value;
                        changes.Clear();
                    }
                    else
                    {
                        var name = step.Args[0].Name;
                        next[name] = initial[name];
                    }
                    current = new Frame(declarations, next, changes);
                    break;
            }
        }
        Publish(next, changes, current);
        return draft.Length == 0 ? null : draft.ToString();
    }

    private void Publish(Dictionary<string, object?> next, Dictionary<string, object?> changes, Frame current)
    {
        state = next;
        edits = changes;
        frame = current;
    }

    private static Dictionary<string, object?> Collect(Frame current, string form)
    {
        var result = new Dictionary<string, object?>();
        foreach (var field in current.Fields.Values)
        {
            var node = field.Node;
            if (field.Form != form || node.Disabled)
                continue;
            if (node.Required && field.Value switch
            {
                null => true,
                string text => string.IsNullOrWhiteSpace(text),
                bool flag => !flag,
                object?[] items => items.Length == 0,
                _ => false
            })
                throw new OpenUiException("Complete all required fields before preparing the draft.");
            result.Add(node.Name, field.IsArray ? new object?[] { field.Value } : field.Value);
        }
        return result;
    }

    // Bound serialized work before allocating an indented JSON string, including alias expansion.
    private static void Measure(object? value, int depth, ref int remaining)
    {
        remaining -= depth * 2 + 3;
        if (depth > 12 || remaining < 0)
            throw new OpenUiException("Draft values are too large or deeply nested.");
        switch (value)
        {
            case Dictionary<string, object?> map:
                foreach (var pair in map)
                {
                    remaining -= pair.Key.Length;
                    Measure(pair.Value, depth + 1, ref remaining);
                }
                break;
            case object?[] items:
                foreach (var item in items)
                    Measure(item, depth + 1, ref remaining);
                break;
            default:
                remaining -= Data.Format(value).Length;
                break;
        }
        if (remaining < 0)
            throw new OpenUiException("Draft exceeds the size limit.");
    }
}
