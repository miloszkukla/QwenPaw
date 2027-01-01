using QwenPaw.Desktop.Views;
using QwenPaw.Portability;

namespace QwenPaw.Desktop.Tests;

public sealed class ScrollMigrationPreviewTests
{
    [Theory]
    [InlineData(true, 1, "1 day of recall")]
    [InlineData(false, 0, "unlimited recall")]
    [InlineData(true, 30, "30 days of recall")]
    public void ShowsReviewedSourceAndEffectiveSettings(bool enabled, int days, string expected)
    {
        var settings = new MigrationScroll("agent.json", enabled, .76, .12, enabled, 45, days, 888);
        var text = ManagementPage.ScrollPreview(settings);
        Assert.Contains(enabled ? "Scroll on" : "Scroll off", text);
        Assert.Contains("agent.json", text);
        Assert.Contains("trigger 76%", text);
        Assert.Contains("reserve 12%", text);
        Assert.Contains(expected, text);
        Assert.Contains(enabled ? "summaries on, 45 s timeout" : "summaries off", text);
        Assert.Contains("888 bytes", text);
        Assert.Contains("default settings", ManagementPage.ScrollPreview(null));
    }
}
