using Avalonia;
using Avalonia.Headless;
using Avalonia.Markup.Xaml;

[assembly: AvaloniaTestApplication(typeof(QwenPaw.Terminal.Tests.TestApplication))]

namespace QwenPaw.Terminal.Tests;

public sealed partial class TestApplication : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApplication>()
        .WithInterFont()
        .UseSkia()
        .UseHarfBuzz()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
