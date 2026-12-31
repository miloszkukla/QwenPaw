using Avalonia;
using QwenPaw.Host;
#if DEBUG
using XamlMcp.Avalonia;
#endif

namespace QwenPaw.Desktop;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        string? profile = null;
        if (args is ["--profile", var path]) profile = path;
        else if (args.Length != 0)
        {
            Console.Error.WriteLine("Use QwenPaw.Desktop [--profile <directory>].");
            return 2;
        }
        var host = new PawHost(profile);
        try
        {
            return BuildAvaloniaApp().AfterSetup(builder => ((App)builder.Instance!).Host = host)
                .StartWithClassicDesktopLifetime(args);
        }
        finally { host.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
#if DEBUG
        .AttachXamlMcp()
#endif
        .LogToTrace();
}
