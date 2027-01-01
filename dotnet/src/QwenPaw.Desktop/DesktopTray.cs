using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using QwenPaw.Host;

namespace QwenPaw.Desktop;

internal sealed class DesktopTray : IDisposable
{
    internal const string Setting = "desktop.closeAction";
    private readonly MainWindow _window;
    private readonly NativeMenuItem _show = new();
    private readonly NativeMenuItem _pending = new();
    private readonly NativeMenuItem _quit = new();
    private TrayIcons? _items;
    private TrayIcon? _icon;
    private bool _closing;
    private bool _disposed;

    internal DesktopTray(MainWindow window)
    {
        _window = window;
        _window.Closing += Closing;
        _window.Closed += Closed;
        RefreshLanguage();
        _show.Click += (_, _) => Show();
        _pending.Click += (_, _) => Review();
        _quit.Click += (_, _) => RequestQuit();
    }

    internal void Install(Application application)
    {
        if (_window.Icon == null || _icon != null || _disposed) return;
        try
        {
            _icon = new TrayIcon();
            _icon.Icon = _window.Icon;
            _icon.ToolTipText = "QwenPaw";
            _icon.Menu = new NativeMenu { _show, _pending, new NativeMenuItemSeparator(), _quit };
            _icon.Clicked += IconClicked;
            _icon.IsVisible = true;
            _items = TrayIcon.GetIcons(application);
            if (_items == null) TrayIcon.SetIcons(application, _items = new());
            _items.Add(_icon);
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or IOException)
        {
            RemoveIcon();
        }
    }

    internal void RefreshLanguage()
    {
        _show.Header = Loc.Get("Tray.Show");
        _pending.Header = Loc.Get("Tray.Pending");
        _quit.Header = Loc.Get("Tray.Quit");
    }

    private void IconClicked(object? sender, EventArgs e) => Show();

    internal void Show()
    {
        if (!_disposed) _window.Model.Guard(_window.Restore);
    }

    internal void Review()
    {
        if (_disposed) return;
        Show();
        if (_closing) return;
        _window.Model.Guard(() => _window.Reminders.Review());
    }

    internal static string Preference(PawHost host) => host.Store.Setting(Setting) switch
    {
        "Keep" => "Keep",
        "Quit" => "Quit",
        _ => "Ask"
    };

    private void Closing(object? sender, WindowClosingEventArgs e)
    {
        if (!e.Cancel && RequestClose(e.CloseReason, e.IsProgrammatic)) e.Cancel = true;
    }

    internal bool RequestClose(WindowCloseReason reason, bool programmatic)
    {
        if (_disposed || programmatic || reason is not (WindowCloseReason.WindowClosing or WindowCloseReason.Undefined))
            return false;
        if (!_closing)
        {
            _window.Model.PauseQueue();
            _closing = true;
            // Do not open a modal window or call Close again in a platform close callback.
            Dispatcher.UIThread.Post(() => _ = _window.Model.GuardAsync(CloseAsync));
        }
        return true;
    }

    private async Task CloseAsync()
    {
        try
        {
            if (_disposed) return;
            var host = _window.Model.Host;
            string choice = Preference(host);
            bool remember = false;
            // A Linux desktop may accept a status notifier without displaying it.
            bool hide = _icon is { IsVisible: true, NativeMenuExporter: not null } &&
                (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());
            if (choice == "Ask")
            {
                _window.Restore();
                var result = await ClosePrompt.AskAsync(_window, hide);
                if (_disposed || result == null) return;
                choice = result.Choice;
                remember = result.Remember;
            }
            if (choice == "Quit" && _window.Model.UnsentCount != 0 && !await ConfirmQuitAsync()) return;
            if (_disposed) return;
            if (remember) host.Store.SetSetting(Setting, choice);
            if (choice == "Quit") _window.Close();
            else if (hide) _window.Hide();
            else _window.WindowState = WindowState.Minimized;
        }
        finally { _closing = false; }
    }

    internal void RequestQuit()
    {
        if (_disposed) return;
        _window.Model.PauseQueue();
        Show();
        if (_closing) return;
        _closing = true;
        _ = _window.Model.GuardAsync(async () =>
        {
            try
            {
                if (!await ConfirmQuitAsync()) return;
                if (!_disposed) _window.Close();
            }
            finally { _closing = false; }
        });
    }

    private Task<bool> ConfirmQuitAsync()
    {
        var model = _window.Model;
        var warnings = new List<string>();
        if (model.UnsentCount > 0) warnings.Add(Loc.Format("FollowUp.Discard", model.UnsentCount));
        if (model.Host.Runtime.Active.Count != 0) warnings.Add(Loc.Get("Tray.Stop"));
        return warnings.Count == 0 ? Task.FromResult(true) :
            model.Actions.ConfirmAsync(Loc.Get("Tray.Quit"), string.Join("\n\n", warnings), Loc.Get("Tray.Quit"));
    }

    private void Closed(object? sender, EventArgs e) => Dispose();

    private void RemoveIcon()
    {
        if (_icon == null) return;
        _icon.Clicked -= IconClicked;
        _items?.Remove(_icon);
        _items = null;
        _icon.Dispose();
        _icon = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Closing -= Closing;
        _window.Closed -= Closed;
        RemoveIcon();
    }
}
