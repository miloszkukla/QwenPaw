using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

/// <summary>Shared native page layout. Each edit form is scoped to the current agent and page.</summary>
public sealed partial class ManagementPage : UserControl
{
    private readonly ShellModel _shell;
    private readonly CancellationTokenSource _page;
    private readonly string _agentId;
    private string? _tab;
    private readonly StackPanel _content = new() { Spacing = 16, MaxWidth = 890, Margin = new Thickness(28, 24) };
    private readonly ScrollViewer _scroll = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private PawHost Host => _shell.Host;
    private AgentProfile Agent => Host.Agent(_agentId);
    private CancellationToken Token => _page.Token;
    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;

    public ManagementPage(ShellModel shell)
    {
        _shell = shell;
        _agentId = shell.Agent.Id;
        _page = CancellationTokenSource.CreateLinkedTokenSource(shell.Lifetime);
        _scroll.Content = _content;
        Content = _scroll;
        AttachedToVisualTree += (_, _) => _ = _shell.GuardAsync(LoadAsync);
        DetachedFromVisualTree += (_, _) => _page.Cancel();
    }

    private async Task LoadAsync()
    {
        _content.Children.Clear();
        switch (_shell.Page)
        {
            case "Models": Models(); break;
            case "Agents": Agents(); break;
            case "Workspace": await WorkspaceAsync(); break;
            case "Skills": Skills(); break;
            case "Schedules": Schedules(); break;
            case "Connections": Connections(); break;
            case "Coding": await CodingAsync(); break;
            case "Apps": await AppsAsync(); break;
            case "Creator": await CreatorAsync(); break;
            case "Inbox": Inbox(); break;
            case "Goals and missions": LoopSettings(); break;
            case "Settings": Settings(); break;
            default: throw new InvalidOperationException("The selected view is unavailable.");
        }
    }

    private string Tabs(params string[] labels)
    {
        _tab ??= labels[0];
        Add(Row(labels.Select(label => ActionButton(label, async () =>
        {
            _tab = label;
            await LoadAsync();
            _scroll.ScrollToHome();
        }, label == _tab ? "active" : "flat")).ToArray()));
        return _tab;
    }

    private Control ListItems<T>(IReadOnlyList<T> items, Func<T, Control> show, string empty, int size = 25)
    {
        if (items.Count == 0) return Text(empty);
        var list = Stack();
        void Fill(int start)
        {
            list.Children.Clear();
            if (items.Count > size)
            {
                var previous = ActionButton("Previous", () => Fill(start - size));
                var next = ActionButton("Next", () => Fill(start + size));
                previous.IsEnabled = start > 0;
                next.IsEnabled = start + size < items.Count;
                list.Children.Add(Pair(Text($"{start + 1}–{Math.Min(start + size, items.Count)} of {items.Count}"),
                    Row(previous, next)));
            }
            foreach (var item in items.Skip(start).Take(size)) list.Children.Add(show(item));
        }
        Fill(0);
        return list;
    }

    private static SelectableTextBlock Selectable(string text, bool code = false)
    {
        var block = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (code) block.Classes.Add("code");
        return block;
    }

    private async Task<string?> PickPathAsync(string title)
    {
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new() { Title = title });
        using var file = files.FirstOrDefault();
        if (file == null) return null;
        return file.TryGetLocalPath() ?? throw new InvalidOperationException("Select a local file.");
    }

    private async Task<string?> SavePathAsync(string title, string name)
    {
        using var file = await Owner.StorageProvider.SaveFilePickerAsync(new()
        {
            Title = title, SuggestedFileName = name, ShowOverwritePrompt = true
        });
        if (file == null) return null;
        return file.TryGetLocalPath() ?? throw new InvalidOperationException("Select a local file.");
    }

    private void Add(params Control[] controls)
    {
        if (!_page.IsCancellationRequested)
            foreach (var control in controls) _content.Children.Add(control);
    }

    private static TextBlock Text(string text, string style = "muted") =>
        new() { Text = text, Classes = { style }, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };

    private static StackPanel Stack(params Control[] controls)
    {
        var panel = new StackPanel { Spacing = 10 };
        foreach (var child in controls) panel.Children.Add(child);
        return panel;
    }

    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var child in controls)
        {
            child.Margin = new Thickness(0, 3, 8, 3);
            row.Children.Add(child);
        }
        return row;
    }

    private static Border Card(params Control[] controls) => new() { Classes = { "card" }, Child = Stack(controls) };

    private static Grid Pair(Control main, Control trailing)
    {
        var grid = new Grid { ColumnDefinitions = new("*,Auto"), ColumnSpacing = 12 };
        Grid.SetColumn(trailing, 1);
        trailing.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(main);
        grid.Children.Add(trailing);
        return grid;
    }

    private static Grid Columns(Control left, Control right)
    {
        var grid = new Grid { ColumnDefinitions = new("*,*"), ColumnSpacing = 12 };
        Grid.SetColumn(right, 1);
        grid.Children.Add(left);
        grid.Children.Add(right);
        return grid;
    }

    private static Control Field(string title, Control input)
    {
        var label = Text(title, "label");
        AutomationProperties.SetName(input, title);
        AutomationProperties.SetLabeledBy(input, label);
        return new StackPanel { Spacing = 6, Children = { label, input } };
    }

    private static TextBox Entry(string? value = null, string? hint = null, int lines = 1) => new()
    {
        Text = value ?? "", PlaceholderText = hint ?? "", TextWrapping = TextWrapping.Wrap, AcceptsReturn = lines > 1,
        MinHeight = lines * 20 + 18, MaxHeight = lines > 1 ? 420 : 84
    };

    private static CheckBox Toggle(string label, bool enabled) => new() { Content = label, IsChecked = enabled };

    private static ComboBox Select(IEnumerable<string> values, string selected) =>
        new() { ItemsSource = values.ToArray(), SelectedItem = selected };

    private Button ActionButton(string label, Func<Task> command, string? style = null)
    {
        var button = new Button { Content = label };
        if (style != null) button.Classes.Add(style);
        button.Click += async (_, _) =>
        {
            if (_page.IsCancellationRequested) return;
            button.IsEnabled = false;
            _shell.Report(null);
            try { await _shell.GuardAsync(command); }
            finally { button.IsEnabled = true; }
        };
        return button;
    }

    private Button ActionButton(string label, Action action, string? style = null) =>
        ActionButton(label, () => { action(); return Task.CompletedTask; }, style);

    private async Task ReloadAsync(string? message = null)
    {
        if (_page.IsCancellationRequested) return;
        _shell.Refresh();
        await LoadAsync();
        if (message != null) _shell.Report(message, false);
    }

    private async Task<string?> FolderAsync(string title)
    {
        var folders = await Owner.StorageProvider.OpenFolderPickerAsync(new() { Title = title });
        using var folder = folders.FirstOrDefault();
        if (folder == null) return null;
        return folder.TryGetLocalPath() ?? throw new InvalidOperationException("Select a local directory.");
    }

    private static string Value(TextBox box) => box.Text?.Trim() ?? "";
    private static string? Optional(TextBox box) => Value(box) is { Length: > 0 } value ? value : null;
}
