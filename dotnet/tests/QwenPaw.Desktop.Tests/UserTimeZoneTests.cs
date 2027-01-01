using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ProfileTimeZoneCanBePreviewedValidatedSavedAndReset()
    {
        await WithWindowAsync(async (window, host) =>
        {
            window.Model.Navigate("Schedules");
            async Task<Window> Open()
            {
                await UntilAsync(() => Named(window, "Time zone") is { IsEnabled: true });
                Press(Named(window, "Time zone")!);
                await UntilAsync(() => window.OwnedWindows.Count > 0);
                return Assert.Single(window.OwnedWindows.OfType<Window>());
            }

            var dialog = await Open();
            var automatic = Element<CheckBox>(dialog, "UseSystemTimeZone");
            var zone = Element<TextBox>(dialog, "ZoneIdentifier");
            var preview = Element<TextBlock>(dialog, "TimeZonePreview");
            Assert.True(automatic.IsChecked);
            Assert.False(zone.IsEnabled);
            automatic.IsChecked = false;
            zone.Text = "Unknown/Place";
            await UntilAsync(() => preview.Text?.Contains("IANA") == true);
            Press(Named(dialog, "Save time zone")!);
            Assert.True(host.UsesSystemTimeZone);
            Assert.True(dialog.IsVisible);
            zone.Text = "Asia/Kathmandu";
            await UntilAsync(() => preview.Text?.Contains("+05:45 (Asia/Kathmandu)") == true);
            Press(Named(dialog, "Save time zone")!);
            await UntilAsync(() => host.TimeZone.Id == "Asia/Kathmandu" &&
                window.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Default time zone · Asia/Kathmandu"));
            await DrawAsync(window, "profile-time-zone");
            dialog = await Open();
            Assert.False(Element<CheckBox>(dialog, "UseSystemTimeZone").IsChecked);
            Element<CheckBox>(dialog, "UseSystemTimeZone").IsChecked = true;
            Press(Named(dialog, "Save time zone")!);
            await UntilAsync(() => host.UsesSystemTimeZone);
        });
    }
}
