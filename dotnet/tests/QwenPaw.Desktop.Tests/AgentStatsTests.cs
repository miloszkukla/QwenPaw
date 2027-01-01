using System.Globalization;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task AgentStatsChartShowsScopedDailyCountsAndNeverIncludesTheMessageText()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "A team chat");
            var today = DateTimeOffset.UtcNow;
            for (int i = 0; i < 30; i++)
            {
                var stamp = today.AddDays(-i);
                int count = 1 + (i * 3 + i / 3) % 6;
                for (int j = 0; j < count; j++)
                {
                    host.Store.Append(chat.Id, new ChatMessage(Role.User, "Private input") { CreatedAt = stamp });
                    if (j % 3 != 0)
                        host.Store.Append(chat.Id, new ChatMessage(Role.Assistant, "Private output") { CreatedAt = stamp });
                }
                host.Store.SaveRun(new RunInfo("usage-" + i, chat.Id, "codex", "demo", RunState.Completed,
                    stamp, stamp, new(count * 85, count * 30, count * 10)));
            }
            window.Model.Navigate("Agents");
            await UntilAsync(() => Named(window, "Statistics") != null);
            Press(Named(window, "Statistics")!);
            await UntilAsync(() => Named(window, "Compare all agents") != null);
            Assert.Single(window.GetVisualDescendants().OfType<InteractivePlot>());
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(),
                b => b.Text?.StartsWith("Private ", StringComparison.Ordinal) == true);
            await DrawAsync(window, "agent-statistics");
            var metric = Element<ComboBox>(window, "StatsMetric");
            metric.SelectedIndex = 2;
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "Cached");
            Press(Named(window, "7 days")!);
            await UntilAsync(() => Named(window, "Compare all agents") != null);
            Assert.Equal(today.AddDays(-6).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                Element<TextBox>(window, "StatsFrom").Text);
            Press(Named(window, "Compare all agents")!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            Assert.Single(dialog.GetVisualDescendants().OfType<InteractivePlot>());
            Press(Named(dialog, "Close")!);
            await UntilAsync(() => window.OwnedWindows.Count == 0);
            Press(Named(window, "Back to agents")!);
            await UntilAsync(() => Named(window, "New agent") != null);
        });
    }
}
