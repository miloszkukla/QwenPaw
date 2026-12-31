using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Styling;
using QwenPaw.Host;

namespace QwenPaw.Desktop;

public partial class App : Application
{
    internal PawHost? Host { get; set; }
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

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
            SetTheme(host.Store.Setting("theme"));
            desktop.MainWindow = new MainWindow(host);
        }
        base.OnFrameworkInitializationCompleted();
    }
}
