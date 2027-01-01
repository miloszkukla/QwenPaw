using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using QwenPaw.Coding;

namespace QwenPaw.Desktop.Views;

public partial class ProjectEditor : Window
{
    private sealed class Document(ProjectTextFile file, TextBox input, Button button)
    {
        public ProjectTextFile File { get; set; } = file;
        public TextBox Input => input;
        public Button Tab => button;
        public string Text => (Input.Text ?? "").ReplaceLineEndings("\n");
        public bool Dirty => File.Text != Text;
    }

    private readonly CancellationTokenSource _stop = new();
    private readonly List<Document> _open = [];
    private readonly Func<GitProject> _project = null!;
    private readonly string _root = "";
    private ProjectListing? _folder;
    private Document? _active;
    private bool _busy;
    private bool _closing;
    private bool _confirmed;

    public ProjectEditor() => InitializeComponent();

    internal ProjectEditor(Window owner, Func<GitProject> project) : this()
    {
        _project = project;
        _root = project().Root;
        Icon = owner.Icon;
        Width = Math.Min(Width, owner.Bounds.Width - 40);
        Height = Math.Min(Height, owner.Bounds.Height - 40);
        Filter.TextChanged += (_, _) => RenderFiles();
        Wrap.IsCheckedChanged += (_, _) =>
        {
            foreach (var doc in _open) SetWrap(doc.Input);
        };
        Opened += (_, _) => _ = RunAsync(() => BrowseAsync(""));
        Closing += OnEditorClosing;
        Closed += (_, _) =>
        {
            _stop.Cancel();
            _stop.Dispose();
        };
        AddHandler(KeyDownEvent, Shortcut, RoutingStrategies.Tunnel);
    }

    private GitProject Current()
    {
        var project = _project();
        if (project.Root != _root)
            throw new InvalidOperationException("The selected project changed. Reopen Project files.");
        return project;
    }

    private void Report(string message, bool error = false)
    {
        Status.Classes.Set("muted", !error);
        Status.Classes.Set("error", error);
        Status.Text = message;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || _closing || _stop.IsCancellationRequested) return;
        _busy = true;
        Surface.IsEnabled = false;
        try { await action(); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex.Message, true); }
        finally
        {
            _busy = false;
            Surface.IsEnabled = true;
        }
    }

    private async Task BrowseAsync(string path)
    {
        var folder = await Current().BrowseAsync(path, _stop.Token);
        if (_stop.IsCancellationRequested) return;
        _folder = folder;
        UpButton.IsEnabled = folder.Parent != null;
        Folder.Text = Path.GetFileName(folder.Directory.Length == 0 ? _root : folder.Directory);
        ToolTip.SetTip(Folder, Path.Combine(_root, folder.Directory));
        Filter.Text = "";
        RenderFiles();
        Report(_root);
    }

    private void RenderFiles()
    {
        if (_folder == null) return;
        var filter = Filter.Text?.Trim() ?? "";
        var rows = _folder.Entries.Where(item => item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        Files.ItemsSource = rows;
        Count.Text = _folder.Truncated ? $"{rows.Length} shown · folder limit reached" :
            rows.Length switch { 0 => "No visible entries", 1 => "1 item", _ => $"{rows.Length} items" };
    }

    private void GoUp(object? sender, RoutedEventArgs e)
    {
        if (_folder?.Parent is { } parent) _ = RunAsync(() => BrowseAsync(parent));
    }

    private void Refresh(object? sender, RoutedEventArgs e) => _ = RunAsync(() => BrowseAsync(_folder?.Directory ?? ""));

    private void OpenItem(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProjectEntry item }) return;
        _ = RunAsync(async () =>
        {
            if (item.IsDirectory) { await BrowseAsync(item.Path); return; }
            if (_open.FirstOrDefault(doc => doc.File.Path == item.Path) is { } existing) { Select(existing); return; }
            RequireSpace();
            AddDocument(await Current().OpenTextAsync(item.Path, _stop.Token));
        });
    }

    private void RequireSpace()
    {
        if (_open.Count >= 12) throw new InvalidOperationException("Close a tab before opening another file.");
    }

    private void NewFile(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_folder == null) return;
        RequireSpace();
        var directory = _folder.Directory;
        var name = await new WindowActions(this).AskAsync("New file", "File name in " + Folder.Text);
        if (name == null) return;
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['/', '\\']) >= 0)
            throw new ArgumentException("Enter a single file name in the open folder.");
        var file = await Current().CreateTextAsync(directory.Length == 0 ? name : directory + "/" + name, "", _stop.Token);
        AddDocument(file);
        await BrowseAsync(directory);
        Report("Created " + file.Path);
    });

    private void SetWrap(TextBox box)
    {
        bool wrap = Wrap.IsChecked == true;
        box.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        ScrollViewer.SetHorizontalScrollBarVisibility(box, wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
    }

    private void AddDocument(ProjectTextFile file, int? position = null)
    {
        if (_stop.IsCancellationRequested) return;
        // A separate control retains each document's selection, scrolling and undo stack.
        var input = new TextBox
        {
            Text = file.Text, AcceptsReturn = true, Classes = { "code" }, MaxLength = GitProject.MaximumTextBytes,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Stretch,
            VerticalContentAlignment = Avalonia.Layout.VerticalAlignment.Top,
            FontSize = 14
        };
        AutomationProperties.SetAutomationId(input, "ProjectFileText");
        AutomationProperties.SetName(input, file.Path);
        SetWrap(input);
        ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Auto);
        var button = new Button { Classes = { "flat" } };
        var doc = new Document(file, input, button);
        ToolTip.SetTip(button, file.Path);
        button.Click += (_, _) => Select(doc);
        input.TextChanged += (_, _) => UpdateTab(doc);
        _open.Insert(position ?? _open.Count, doc);
        Tabs.Children.Insert(position ?? Tabs.Children.Count, button);
        Select(doc);
    }

    private void Select(Document? doc)
    {
        _active = doc;
        Editor.Content = doc?.Input;
        Empty.IsVisible = doc == null;
        Toolbar.IsVisible = Options.IsVisible = doc != null;
        foreach (var item in _open) item.Tab.Classes.Set("active", item == doc);
        if (doc == null) { Report(_root); return; }
        UpdateTab(doc);
        Report(doc.File.Path);
        Dispatcher.UIThread.Post(() =>
        {
            if (_active != doc || _stop.IsCancellationRequested) return;
            doc.Tab.BringIntoView();
            doc.Input.Focus();
        }, DispatcherPriority.Loaded);
    }

    private void UpdateTab(Document doc)
    {
        bool dirty = doc.Dirty;
        doc.Tab.Content = Path.GetFileName(doc.File.Path) + (dirty ? " •" : "");
        if (_active != doc) return;
        SaveButton.IsEnabled = dirty;
        FileName.Text = doc.File.Path;
        Format.Text = $"{doc.File.EncodingName} · {doc.File.LineEnding} · " +
            (dirty ? "Unsaved changes" : $"{doc.File.ByteCount:N0} bytes");
    }

    private void SaveFile(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_active is not { Dirty: true } doc) return;
        doc.File = await Current().SaveTextAsync(doc.File, doc.Text, _stop.Token);
        UpdateTab(doc);
        Report("Saved " + doc.File.Path);
    });

    private void Reload(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_active is not { } doc || !await DiscardAsync(doc)) return;
        var file = await Current().OpenTextAsync(doc.File.Path, _stop.Token);
        // A reload discards the old undo history together with the old snapshot.
        int index = _open.IndexOf(doc);
        Tabs.Children.Remove(doc.Tab);
        _open.Remove(doc);
        AddDocument(file, index);
        Report("Reloaded " + file.Path);
    });

    private Task<bool> DiscardAsync(Document doc) => !doc.Dirty ? Task.FromResult(true) :
        new WindowActions(this).ConfirmAsync("Discard changes?", "Discard unsaved edits to " + doc.File.Path + "?", "Discard");

    private void CloseFile(object? sender, RoutedEventArgs e) => _ = RunAsync(async () =>
    {
        if (_active is not { } doc || !await DiscardAsync(doc)) return;
        int index = _open.IndexOf(doc);
        Tabs.Children.Remove(doc.Tab);
        _open.Remove(doc);
        Select(_open.Count == 0 ? null : _open[Math.Min(index, _open.Count - 1)]);
    });

    private void Done(object? sender, RoutedEventArgs e) => Close();

    private void OnEditorClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_confirmed) return;
        if (_busy || _closing) { e.Cancel = true; return; }
        var pending = _open.Where(doc => doc.Dirty).Select(doc => doc.File.Path).ToArray();
        if (pending.Length == 0) return;
        e.Cancel = true;
        _closing = true;
        Surface.IsEnabled = false;
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                if (!IsVisible || !await new WindowActions(this).ConfirmAsync("Close project files?",
                    "Discard unsaved changes in these files?\n\n" + string.Join('\n', pending), "Discard and close")) return;
                _confirmed = true;
                Close();
            }
            catch (Exception ex) { Report(ex.Message, true); }
            finally
            {
                _closing = false;
                Surface.IsEnabled = true;
            }
        });
    }

    private void Shortcut(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != (OperatingSystem.IsMacOS() ? KeyModifiers.Meta : KeyModifiers.Control)) return;
        switch (e.Key)
        {
            case Key.S: SaveFile(sender, e); break;
            case Key.W: CloseFile(sender, e); break;
            case Key.N: NewFile(sender, e); break;
            default: return;
        }
        e.Handled = true;
    }
}
