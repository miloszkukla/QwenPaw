using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task RecallSettingsPreserveTranscriptAndCanReturnToUnlimited()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default");
            var original = new ScrollOptions(ReserveRatio: .18, TriggerRatio: .75);
            original.Save(host.Store, "default");
            window.Model.Navigate("Models");
            await UntilAsync(() => Named(window, "Context") != null);
            Press(Named(window, "Context")!);
            await UntilAsync(() => Named(window, "Save recall access") != null);
            foreach (var days in new[] { "21", "0" })
            {
                Element<TextBox>(window, "ScrollRecallDays").Text = days;
                Press(Named(window, "Save recall access")!);
                var expected = original with { HistoryRetentionDays = days == "0" ? 0 : 21 };
                await UntilAsync(() => ScrollOptions.Load(host.Store, "default") == expected &&
                    Named(window, "Save recall access") != null);
                Assert.Equal(days, Element<TextBox>(window, "ScrollRecallDays").Text);
                Assert.NotNull(host.Store.GetChat(chat.Id));
                if (days == "21") await DrawAsync(window, "scroll-access");
            }
        });
    }
}
