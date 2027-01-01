using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;

namespace QwenPaw.Terminal;

/// <summary>A user-operated local shell. Construction and opening never start a process.</summary>
public sealed partial class TerminalWindow : Window
{
    private const string Shortcuts = "Ctrl+C interrupts · Ctrl+Shift+C / V copies or pastes · F6 switches focus";
    private readonly string _directory = "";
    private readonly Func<string, int, int, ITerminalPty> _launch = Launch;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private TerminalSession? _session;
    private TerminalSize _size;
    private ScreenFrame? _frame;
    private bool _closed, _active;
    private double _cellWidth;

    // Avalonia's runtime XAML loader has no project context. Keep that surface inert.
    [System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
    public TerminalWindow()
    {
        InitializeComponent();
        StartButton.IsEnabled = Output.IsEnabled = false;
        DirectoryLabel.Text = "Open a trusted project from Coding first.";
    }

    public TerminalWindow(string directory) : this(directory, Launch) { }

    internal TerminalWindow(string directory, Func<string, int, int, ITerminalPty> launch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Path.IsPathFullyQualified(directory) || !TerminalInput.Printable(directory) ||
            OperatingSystem.IsWindows() && !char.IsAsciiLetter(directory[0]))
            throw new ArgumentException("Choose a trusted, absolute local directory.", nameof(directory));
        _directory = Path.GetFullPath(directory);
        if (!Directory.Exists(_directory)) throw new DirectoryNotFoundException("The selected directory is unavailable.");
        _launch = launch;
        InitializeComponent();
        Folder.Text = DirectoryLabel.Text = _directory;
        ToolTip.SetTip(Folder, _directory);
        Output.IsEnabled = false;
        Opened += (_, _) =>
        {
            if (Owner is Window parent) Icon = parent.Icon;
            if (launch == Launch && !UnixPty.Supported && !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
            {
                StartButton.IsEnabled = false;
                Message("Requires Linux 5.4 with glibc 2.36 or Windows 10 version 1809 or later.", true);
            }
            else StartButton.Focus();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _timer.Stop();
            _session?.Stop();
            _session = null;
            DismissReview();
            _frame = null;
            Output.Text = "";
        };
        _timer.Tick += (_, _) => RenderSession();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnText, RoutingStrategies.Tunnel);
    }

    private static ITerminalPty Launch(string directory, int rows, int columns)
    {
        if (OperatingSystem.IsWindows()) return WindowsPty.Start(directory, rows, columns);
        if (OperatingSystem.IsLinux()) return UnixPty.Start(directory, rows, columns);
        throw new PlatformNotSupportedException();
    }

    private TerminalSize MeasureTerminal()
    {
        if (_cellWidth <= 0)
        {
            using var layout = new TextLayout("0000000000", new Typeface(Output.FontFamily), Output.FontSize, Output.Foreground);
            _cellWidth = Math.Max(1, layout.Width / 10);
        }
        var bounds = Output.Bounds;
        return new(Math.Clamp((int)((bounds.Height - 24) / Output.LineHeight), 5, 120),
            Math.Clamp((int)((bounds.Width - 30) / _cellWidth), 20, 320));
    }

    private void Message(string text, bool error = false)
    {
        Notice.Classes.Set("error", error);
        Notice.Classes.Set("muted", !error);
        Notice.Text = text;
    }

    private async void StartClick(object? sender, RoutedEventArgs e)
    {
        if (_directory.Length == 0 || _closed || _session != null || !IsVisible) return;
        _size = MeasureTerminal();
        var size = _size;
        var directory = _directory;
        var launch = _launch;
        var session = new TerminalSession(size, () => launch(directory, size.Rows, size.Columns));
        _session = session;
        _frame = null;
        Output.Text = "";
        Output.IsEnabled = true;
        Welcome.IsVisible = RestartButton.IsVisible = false;
        Actions.IsVisible = StopButton.IsVisible = StopButton.IsEnabled = true;
        CopyButton.IsEnabled = PasteButton.IsEnabled = ClearButton.IsEnabled = false;
        State.Text = "Starting…";
        Message("");
        Output.Focus();
        _timer.Start();
        var result = await session.Completion;
        if (_closed || !ReferenceEquals(_session, session)) return;
        _timer.Stop();
        DismissReview();
        Paint(session);
        _session = null;
        _active = false;
        StopButton.IsVisible = PasteButton.IsEnabled = false;
        RestartButton.IsVisible = true;
        State.Text = result.Error != null ? "Unavailable" : result.Stopped ? "Stopped" :
            result.Code is { } code ? $"Exited ({code})" : "Exited";
        Message(result.Error ?? "Start a new shell to continue.", result.Error != null);
    }

    private void RenderSession()
    {
        if (_session is not { Running: true } session) return;
        if (!_active)
        {
            _active = true;
            PasteButton.IsEnabled = true;
            State.Text = OperatingSystem.IsWindows() ? "cmd.exe" : "bash";
            Message(Shortcuts);
        }
        if (session.FixedSize is { } fixedSize)
        {
            _size = fixedSize;
            Dimensions.Text = $"{_size.Columns} × {_size.Rows} · fixed";
        }
        else
        {
            var size = MeasureTerminal();
            if (size != _size && session.TryResize(size)) _size = size;
            Dimensions.Text = $"{_size.Columns} × {_size.Rows}";
        }
        // Keep the text stable during selection, even under a flood of output.
        if (Output.SelectionStart == Output.SelectionEnd) Paint(session);
    }

    private void Paint(TerminalSession session)
    {
        if (session.TakeFrame() is not { } frame) return;
        _frame = frame;
        // Reduce expensive text layout work when scrollback is long.
        _timer.Interval = TimeSpan.FromMilliseconds(frame.Text.Length > 65536 ? 200 : 50);
        Output.Text = frame.Text;
        Output.CaretIndex = frame.Caret;
        Output.SelectionStart = Output.SelectionEnd = frame.Caret;
        Output.CaretBrush = frame.CursorVisible ? Output.Foreground : Brushes.Transparent;
        CopyButton.IsEnabled = ClearButton.IsEnabled = frame.Text.Length > 0;
    }

    private void StopClick(object? sender, RoutedEventArgs e)
    {
        if (_session == null) return;
        _session.Stop();
        StopButton.IsEnabled = PasteButton.IsEnabled = false;
        State.Text = "Stopping…";
        Message("");
    }

    private void ClearClick(object? sender, RoutedEventArgs e)
    {
        Output.Text = "";
        _frame = null;
        if (_session is { } session)
        {
            session.Clear();
            Paint(session);
        }
        CopyButton.IsEnabled = ClearButton.IsEnabled = false;
        Output.Focus();
    }
}
