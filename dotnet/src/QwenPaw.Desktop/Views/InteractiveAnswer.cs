using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using QwenPaw.OpenUI;

namespace QwenPaw.Desktop.Views;

/// <summary>Local controls for a parsed answer. The sole host operation stages editable text.</summary>
public sealed partial class InteractiveAnswer : Border
{
    protected override Type StyleKeyOverride => typeof(Border);

    private readonly OpenUiDocument _document;
    private readonly Func<string, bool> _prepare;
    private readonly List<(string Id, Action<OpenUiNode> Update)> _bindings = [];
    private readonly Dictionary<string, string> _invalid = [];
    private readonly TextBlock _feedback = Text("", "error");
    private bool _sync;

    internal static int Weight(OpenUiNode node) => 1 + node.Rows.Count * node.Columns.Count + node.Options.Count +
        node.Series.Count * node.Categories.Count + node.Children.Sum(Weight);

    public InteractiveAnswer(OpenUiDocument document, string source, Func<string, bool> prepare)
    {
        _document = document;
        _prepare = prepare;
        Classes.Add("card");
        var reset = new Button { Content = "Reset", Classes = { "flat" } };
        reset.Click += (_, _) => Change(() => { _document.Reset(); _invalid.Clear(); });
        var header = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 8 };
        header.Children.Add(Text("Interactive answer", "label"));
        header.Children.Add(reset);
        Grid.SetColumn(reset, 1);
        _feedback.IsVisible = false;
        AutomationProperties.SetName(_feedback, "Interactive answer status");
        var code = new SelectableTextBlock { Text = source, TextWrapping = TextWrapping.Wrap, Classes = { "code" } };
        Child = new StackPanel
        {
            Spacing = 10, Children =
            {
                header, Text("Controls work locally. Review any draft before sending. Keep secrets out of forms.", "muted"),
                Build(document.Root), _feedback, new Expander
                {
                    Header = "View source", Content = code, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                }
            }
        };
        Refresh();
    }

    private static TextBlock Text(string text, string? style = null)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (style != null) label.Classes.Add(style);
        return label;
    }

    private static IEnumerable<OpenUiNode> Tree(OpenUiNode node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var part in Tree(child)) yield return part;
    }

    private void Refresh(string? editor = null)
    {
        _sync = true;
        try
        {
            var nodes = Tree(_document.Root).ToDictionary(n => n.Id);
            _typing = editor;
            foreach (var (id, update) in _bindings) update(nodes[id]);
        }
        finally { _typing = null; _sync = false; }
    }

    // Keep an in-progress decimal such as 12. intact while the user is typing.
    private string? _typing;
    private void SyncEditor(TextBox editor, string id, string value)
    {
        if (id != _typing && !_invalid.ContainsKey(id) && editor.Text != value) editor.Text = value;
    }

    private void Notify(string? text)
    {
        _feedback.Text = text;
        _feedback.IsVisible = !string.IsNullOrEmpty(text);
    }

    private bool Change(Action change, string? editor = null)
    {
        if (_sync) return false;
        try
        {
            change();
            if (Weight(_document.Root) > 1200)
            {
                _document.Reset();
                _invalid.Clear();
                Refresh();
                Notify("The updated answer was too large. Controls have been reset.");
                return false;
            }
            if (editor != null) _invalid.Remove(editor);
            Refresh(editor);
            Notify(_invalid.Values.FirstOrDefault());
            return true;
        }
        catch (OpenUiException ex)
        {
            if (editor != null) _invalid[editor] = ex.Message;
            Notify(ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A malformed update cannot leave partially reconciled fields active.
            IsEnabled = false;
            Notify("The updated answer could not be displayed safely. Reopen this chat to reset it.");
            return false;
        }
    }

    private void Activate(string id)
    {
        if (_invalid.Count > 0) { Notify(_invalid.Values.First()); return; }
        string? draft = null;
        if (!Change(() => draft = _document.Activate(id))) return;
        if (draft != null && !_prepare(draft))
            Notify("Use this answer in an idle local chat with an empty draft.");
    }

    private Control Build(OpenUiNode node)
    {
        Control body;
        switch (node.Kind)
        {
            case OpenUiKind.Tabs:
                var tabs = node.Children.Select(child =>
                {
                    var tab = new TabItem { Header = child.Label, Content = Build(child) };
                    _bindings.Add((child.Id, n => tab.Header = n.Label));
                    return tab;
                }).ToArray();
                return new TabControl { ItemsSource = tabs, SelectedIndex = 0 };
            case OpenUiKind.Stack or OpenUiKind.Tab or OpenUiKind.Card or OpenUiKind.Form or OpenUiKind.Row:
                bool row = node.Kind == OpenUiKind.Row;
                Panel group = row ? new WrapPanel() : new StackPanel { Spacing = 10 };
                foreach (var child in node.Children)
                {
                    var item = Build(child);
                    if (row)
                    {
                        item.Margin = new Thickness(0, 0, 8, 6);
                        item.MaxWidth = 340;
                        if (child.Kind is not (OpenUiKind.Button or OpenUiKind.Text)) item.MinWidth = 150;
                    }
                    group.Children.Add(item);
                }
                if (node.Kind != OpenUiKind.Card) return group;
                body = new Border { Classes = { "snippet" }, Child = group };
                break;
            case OpenUiKind.Button:
                var button = new Button { Content = node.Label, Classes = { "primary" } };
                button.Click += (_, _) => Activate(node.Id);
                _bindings.Add((node.Id, n => { button.Content = n.Label; button.IsEnabled = !n.Disabled; }));
                return button;
            case OpenUiKind.Divider:
                body = new Border { Classes = { "rule" } };
                break;
            case OpenUiKind.Table:
                body = Table(node);
                break;
            case OpenUiKind.Chart:
                body = Chart(node);
                break;
            case OpenUiKind.Switch or OpenUiKind.Checkbox:
                ToggleButton toggle = node.Kind == OpenUiKind.Switch ? new ToggleSwitch() : new CheckBox();
                toggle.IsCheckedChanged += (_, _) => Change(() => _document.SetChecked(node.Id, toggle.IsChecked == true));
                _bindings.Add((node.Id, n =>
                {
                    toggle.IsChecked = n.Checked;
                    toggle.Content = n.Label;
                    toggle.IsEnabled = !n.Disabled;
                    AutomationProperties.SetName(toggle, n.Label);
                }));
                if (node.Kind == OpenUiKind.Checkbox) return toggle;
                body = toggle;
                break;
            case OpenUiKind.Slider:
                body = SliderField(node);
                break;
            case OpenUiKind.Select or OpenUiKind.Radio or OpenUiKind.Checkboxes:
                body = Choices(node);
                break;
            case OpenUiKind.Input or OpenUiKind.Number or OpenUiKind.Date or OpenUiKind.TextArea:
                var editor = Editor(node.Id, node.Kind == OpenUiKind.TextArea, value => _document.SetValue(node.Id, value));
                _bindings.Add((node.Id, n =>
                {
                    SyncEditor(editor, n.Id, n.Value);
                    editor.PlaceholderText = n.Kind == OpenUiKind.Date ? "YYYY-MM-DD" : n.Placeholder;
                }));
                body = editor;
                break;
            default:
                var text = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
                if (node.Kind == OpenUiKind.Code) text.Classes.Add("code");
                if (node.Kind is OpenUiKind.Metric or OpenUiKind.Heading)
                {
                    text.FontSize = node.Kind == OpenUiKind.Metric ? 24 : 18;
                    text.FontWeight = FontWeight.SemiBold;
                }
                _bindings.Add((node.Id, n => text.Text = n.Text));
                body = node.Kind == OpenUiKind.Callout ? new Border { Classes = { "snippet" }, Child = text } : text;
                break;
        }

        var caption = Text(node.Label, "label");
        AutomationProperties.SetLabeledBy(body, caption);
        _bindings.Add((node.Id, n =>
        {
            caption.Text = n.Label + (n.Required ? " (required)" : "");
            caption.IsVisible = n.Label.Length > 0;
            if (caption.IsVisible) AutomationProperties.SetName(body, n.Label);
            body.IsEnabled = !n.Disabled;
        }));
        return new StackPanel { Spacing = 5, Children = { caption, body } };
    }

    private TextBox Editor(string id, bool multiline, Action<string> assign)
    {
        var editor = new TextBox
        {
            MaxLength = 4096, TextWrapping = TextWrapping.Wrap, AcceptsReturn = multiline,
            MinHeight = multiline ? 88 : 34, MaxHeight = multiline ? 200 : 80
        };
        editor.PropertyChanged += (_, args) =>
        {
            if (args.Property == TextBox.TextProperty && !_sync)
                Change(() => assign(editor.Text ?? ""), id);
        };
        return editor;
    }

    private Control SliderField(OpenUiNode node)
    {
        var slider = new Slider
        {
            Minimum = node.Min, Maximum = node.Max, Value = node.Number, TickFrequency = node.Step,
            SmallChange = node.Step, LargeChange = node.Step, IsSnapToTickEnabled = true, MinWidth = 100
        };
        var value = Text(node.Value, "label");
        slider.ValueChanged += (_, _) => Change(() => _document.SetNumber(node.Id, slider.Value), node.Id);
        _bindings.Add((node.Id, n =>
        {
            AutomationProperties.SetName(slider, n.Label);
            slider.Maximum = n.Max;
            slider.Minimum = n.Min;
            slider.TickFrequency = n.Step;
            slider.SmallChange = slider.LargeChange = n.Step;
            slider.Value = n.Number;
            value.Text = n.Value;
        }));
        Grid.SetColumn(value, 1);
        return new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 10, Children = { slider, value } };
    }

    private Control Choices(OpenUiNode node)
    {
        OpenUiChoice[] current = [];
        if (node.Kind == OpenUiKind.Select)
        {
            var pick = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            pick.SelectionChanged += (_, _) =>
            {
                if (!_sync && pick.SelectedIndex >= 0 && pick.SelectedIndex < current.Length)
                    Change(() => _document.SetValue(node.Id, current[pick.SelectedIndex].Value), node.Id);
            };
            _bindings.Add((node.Id, n =>
            {
                if (!current.SequenceEqual(n.Options))
                {
                    current = n.Options.ToArray();
                    pick.ItemsSource = current.Select(c => c.Label).ToArray();
                }
                pick.PlaceholderText = n.Placeholder;
                pick.SelectedIndex = Array.FindIndex(current, c => c.Value == n.Value);
            }));
            return pick;
        }

        var panel = new WrapPanel();
        var group = Guid.NewGuid().ToString("N");
        _bindings.Add((node.Id, n =>
        {
            if (!current.SequenceEqual(n.Options))
            {
                current = n.Options.ToArray();
                panel.Children.Clear();
                foreach (var option in current)
                {
                    ToggleButton check = n.Kind == OpenUiKind.Radio ? new RadioButton { GroupName = group } : new CheckBox();
                    check.Content = option.Label;
                    check.Margin = new Thickness(0, 0, 12, 4);
                    panel.Children.Add(check);
                    check.IsCheckedChanged += (_, _) =>
                    {
                        if (_sync) return;
                        if (n.Kind == OpenUiKind.Radio)
                        {
                            if (check.IsChecked == true) Change(() => _document.SetValue(n.Id, option.Value), n.Id);
                        }
                        else Change(() => _document.SetValues(n.Id, current.Where((_, i) =>
                            ((ToggleButton)panel.Children[i]).IsChecked == true).Select(c => c.Value)), n.Id);
                    };
                }
            }
            for (int i = 0; i < current.Length; i++)
                ((ToggleButton)panel.Children[i]).IsChecked = n.Kind == OpenUiKind.Radio ?
                    current[i].Value == n.Value : n.Selected.Contains(current[i].Value);
        }));
        return panel;
    }
}
