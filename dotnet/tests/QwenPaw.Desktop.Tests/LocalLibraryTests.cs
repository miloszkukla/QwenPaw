using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Host;
using QwenPaw.Local;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task LocalLibraryShowsAnUnavailableReferenceAndForgetsItOnlyAfterConfirmation()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            string model = Path.Combine(host.Root, "sample.gguf");
            var entry = new LocalModelEntry("example", model, 512, new string('a', 64), 3,
                DateTimeOffset.UtcNow, Guid.NewGuid().ToString("N"));
            var path = Path.Combine(Directory.CreateDirectory(Path.Combine(host.Root, "models")).FullName, "gguf-library.json");
            File.WriteAllText(path, JsonSerializer.Serialize(new { Version = 1, Entries = new[] { entry } }));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            var registered = ModelRouter.GgufProfile(entry);
            host.Store.SaveProvider(registered);
            window.Model.Navigate("Models");
            await UntilAsync(() => Named(window, "Local files") != null);
            Press(Named(window, "Local files")!);
            await UntilAsync(() => Named(window, "Forget") != null);
            await DrawAsync(window, "local-model-files");
            Assert.Null(Named(window, "Use model"));
            Assert.Contains(window.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == entry.Sha256);
            Assert.False(host.Models.IsReadyFor(registered));
            Assert.False(host.Models.IsRunning);
            Press(Named(window, "Forget")!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            Assert.Single(window.OwnedWindows.OfType<Window>()).Close(false);
            await UntilAsync(() => Named(window, "Forget") != null);
            Assert.Equal(entry, Assert.Single(host.Models.Library.List()));
            Press(Named(window, "Forget")!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            Assert.Single(window.OwnedWindows.OfType<Window>()).Close(true);
            await UntilAsync(() => host.Models.Library.List().Count == 0);
            Assert.DoesNotContain(host.Store.Providers(), p => p.Id == registered.Id);
            Assert.False(File.Exists(model));
            Assert.Null(loop.Last);
        }, loop);
    }
}
