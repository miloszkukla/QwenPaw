using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using QwenPaw.Host;

namespace QwenPaw.Desktop;

public partial class App : Application
{
    internal PawHost? Host { get; set; }
    private Avalonia.Controls.ResourceDictionary? _translations;
    private DesktopTray? _tray;

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        SetLanguage(null);
    }

    internal void SetLanguage(string? language)
    {
        var next = Loc.Select(language);
        var dictionaries = Resources.MergedDictionaries;
        if (_translations == null) dictionaries.Add(next);
        else dictionaries[dictionaries.IndexOf(_translations)] = next;
        _translations = next;
        _tray?.RefreshLanguage();
    }

    internal void RestoreLanguage(PawHost host) => SetLanguage(host.Store.Setting(Loc.SettingName));

    public static void SetTheme(string? variant)
    {
        if (Current != null) Current.RequestedThemeVariant = variant switch
        {
            "Light" => ThemeVariant.Light,
            "Dark" => ThemeVariant.Dark,
            _ => ThemeVariant.Default
        };
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop && Host is { } host)
        {
            RestoreLanguage(host);
            SetTheme(host.Store.Setting("theme"));
            var window = new MainWindow(host);
            desktop.MainWindow = window;
            _tray = new DesktopTray(window);
            _tray.Install(this);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
