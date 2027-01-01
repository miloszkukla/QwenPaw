using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QwenPaw.Core;
using QwenPaw.ScreenCapture;

namespace QwenPaw.Desktop;

public sealed partial class WindowActions
{
    internal ScreenCaptureService CaptureService { get; set; } = new();

    public async Task<Attachment?> CaptureScreenAsync(string model, Func<bool> current, CancellationToken token)
    {
        if (!current()) return null;
        var service = CaptureService;
        if (!service.IsSupported) throw new PlatformNotSupportedException(service.UnavailableReason);
        var scope = service.Scope switch
        {
            ScreenCaptureScope.VirtualDesktop => "your Windows desktop across all monitors",
            ScreenCaptureScope.MainDisplay => "your main display",
            ScreenCaptureScope.X11Screen => "the whole X11 screen, including monitors on the same display",
            _ => throw new PlatformNotSupportedException("No screen capture backend is available.")
        };
        var minimize = new CheckBox { Content = "Minimize QwenPaw during capture", IsChecked = true };
        var explanation = new TextBlock
        {
            Text = $"Preview {scope} once. This can include private windows, notifications and credentials. " +
                "Close or hide sensitive content before continuing. The preview stays on this device.",
            TextWrapping = TextWrapping.Wrap
        };
        var warning = new StackPanel { Spacing = 12, Children = { explanation, minimize } };
        if (!await DialogAsync(owner, "Capture a screenshot?", warning, "Capture once", token: token) || !current())
            return null;

        var prior = owner.WindowState;
        CapturedScreen image;
        try
        {
            if (minimize.IsChecked == true)
            {
                owner.WindowState = WindowState.Minimized;
                await Task.Delay(350, token);
            }
            if (!current()) return null;
            image = await service.CaptureAsync(userInitiated: true, cancellationToken: token);
        }
        finally
        {
            if (minimize.IsChecked == true && owner.IsVisible && !token.IsCancellationRequested)
                owner.WindowState = prior;
        }
        using (image)
        {
            if (!current()) return null;
            using var png = image.OpenPng();
            using var bitmap = new Bitmap(png);
            var view = new Image { Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 380 };
            AutomationProperties.SetName(view, "Local screenshot preview");
            var description = new TextBlock
            {
                Text = $"{image.Width} × {image.Height} · {image.ByteCount / 1024d:N0} KiB · PNG\n" +
                    $"Review the image for private content. Attach adds it to the draft for {model}. " +
                    "Sending the message shares the image with the selected model and saves it in chat history.",
                TextWrapping = TextWrapping.Wrap
            };
            var review = new StackPanel { Spacing = 12, Children = { view, description } };
            if (!await DialogAsync(owner, "Review screenshot", review, "Attach to draft", token: token) || !current())
                return null;
            var bytes = image.CopyPng();
            try { return new($"screenshot-{DateTime.Now:yyyyMMdd-HHmmss}.png", "image/png", Convert.ToBase64String(bytes)); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
        }
    }
}
