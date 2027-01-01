using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.OpenUI;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task StatisticsAsync(AgentProfile profile)
    {
        _content.Children.Clear();
        _scroll.ScrollToHome();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var from = Entry(Iso(today.AddDays(-30)));
        var through = Entry(Iso(today));
        AutomationProperties.SetAutomationId(from, "StatsFrom");
        AutomationProperties.SetAutomationId(through, "StatsThrough");
        var results = Stack();
        CancellationTokenSource? active = null;
        Add(Pair(Text(profile.Name + " · Statistics", "title"), ActionButton("Back to agents", async () =>
        {
            active?.Cancel();
            await LoadAsync();
        }, "flat")), Pair(Columns(Field("From · UTC", from), Field("Through · UTC", through)),
            Row(ActionButton("7 days", () => Range(7)), ActionButton("30 days", () => Range(30)),
                ActionButton("90 days", () => Range(90)), ActionButton("Apply dates", Refresh, "primary"))),
            results);
        await Refresh();

        static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Task Range(int days)
        {
            from.Text = Iso(today.AddDays(1 - days));
            through.Text = Iso(today);
            return Refresh();
        }

        async Task Refresh()
        {
            if (!DateOnly.TryParseExact(Value(from), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first)
                || !DateOnly.TryParseExact(Value(through), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var last)
                || last < first || last.DayNumber - first.DayNumber >= PawStore.AgentStatsMaxDays)
                throw new ArgumentException("Choose 1 to 365 days using YYYY-MM-DD.");
            active?.Cancel();
            using var request = CancellationTokenSource.CreateLinkedTokenSource(Token);
            active = request;
            try
            {
                results.Children.Clear();
                results.Children.Add(Text("Reading local activity…"));
                var stats = await Host.Store.AgentStatsAsync(profile.Id, first, last, request.Token);
                if (request.IsCancellationRequested || !results.IsAttachedToVisualTree()) return;
                results.Children.Clear();
                var totals = stats.Totals;
                results.Children.Add(Columns(Columns(Metric("Active sessions", totals.ActiveSessions),
                    Metric("Messages", totals.TotalMessages)), Columns(Metric("Model calls", totals.ModelCalls),
                    Metric("Tool requests", totals.ToolCalls))));
                results.Children.Add(DailyChart(stats));
                results.Children.Add(Card(Pair(Text("Tokens", "section"), Text($"{totals.TotalTokens:N0} total", "label")),
                    Row(Text($"Input  {totals.InputTokens:N0}"), Text($"Output  {totals.OutputTokens:N0}"),
                        Text($"Cached input  {totals.CachedTokens:N0}")),
                    Text("Model calls include requests with reported usage. Cached input is included in the input count.")));
                results.Children.Add(Card(Text("By channel", "section"), ListItems(stats.Channels, c =>
                    Pair(Text(c.Channel, "label"), Text($"{c.SessionCount:N0} sessions · {c.UserMessages:N0} user · " +
                        $"{c.AssistantMessages:N0} assistant")), "No channel activity during this period.")));
                results.Children.Add(Pair(Text("Daily counts · " + Iso(first) + " to " + Iso(last), "section"),
                    ActionButton("Compare all agents", () => OverallTrendAsync(first, last), "flat")));
                results.Children.Add(ListItems(stats.Daily.Reverse().ToArray(), day =>
                    Card(Pair(Text(Iso(day.Date), "label"), Text($"{day.Totals.ActiveSessions:N0} active sessions")),
                        Text($"{day.Totals.UserMessages:N0} user · {day.Totals.AssistantMessages:N0} assistant · " +
                            $"{day.Totals.ModelCalls:N0} model calls · {day.Totals.ToolCalls:N0} tool requests · " +
                            $"{day.Totals.TotalTokens:N0} tokens")), "", 7));
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            finally
            {
                if (active == request)
                {
                    active = null;
                    if (results.Children.Count == 1) results.Children.Clear();
                }
            }
        }

        static Border Metric(string label, long value) => Card(Text(label), Text(value.ToString("N0"), "title"));
    }

    private static Control DailyChart(AgentStatsSummary stats)
    {
        var metric = Select(["Messages", "Calls and tools", "Tokens"], "Messages");
        AutomationProperties.SetAutomationId(metric, "StatsMetric");
        var days = stats.Daily;
        var chart = Stack();
        metric.SelectionChanged += (_, _) => Render();
        Render();
        return Card(Pair(Text("Daily activity", "section"), metric), chart);

        OpenUiSeries Series(string name, Func<AgentStatsTotals, long> getter) =>
            new(name, days.Select(d => (double)getter(d.Totals)).ToArray());

        void Render()
        {
            OpenUiSeries[] series = metric.SelectedIndex switch
            {
                1 => [Series("Model calls", t => t.ModelCalls), Series("Tool requests", t => t.ToolCalls)],
                2 => [Series("Input", t => t.InputTokens), Series("Output", t => t.OutputTokens), Series("Cached", t => t.CachedTokens)],
                _ => [Series("User", t => t.UserMessages), Series("Assistant", t => t.AssistantMessages)]
            };
            chart.Children.Clear();
            chart.Children.Add(ActivityPlot(days.Select(d => d.Date), series));
        }
    }

    private async Task OverallTrendAsync(DateOnly from, DateOnly through)
    {
        var days = await Host.Store.OverallAgentActivityAsync(from, through, Token);
        var chart = ActivityPlot(days.Select(d => d.Date),
            [new("Model calls", days.Select(d => (double)d.ModelCalls).ToArray()),
             new("Tool requests", days.Select(d => (double)d.ToolCalls).ToArray())]);
        await WindowActions.DialogAsync(Owner, "All agents", Stack(
            Text("Combined daily counts across this profile, including archived chats."), chart), "Close", token: Token);
    }

    private static StackPanel ActivityPlot(IEnumerable<DateOnly> dates, OpenUiSeries[] series)
    {
        var labels = dates.Select(date => date.ToString("MMM d", CultureInfo.CurrentCulture)).ToArray();
        var chart = new OpenUiNode
        {
            Id = "agent-activity", Kind = OpenUiKind.Chart, Label = "Daily activity",
            ChartType = labels.Length <= 31 ? "bar" : "line", Categories = labels, Series = series
        };
        var detail = Text("", "label");
        var plot = new InteractivePlot(chart, value => detail.Text = value);
        plot.Update(chart, labels.Length - 1);
        var legend = Row([.. series.Select((s, i) => new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6,
            Children =
            {
                new Border { Background = InteractivePlot.ColorAt(i), Width = 10, Height = 10, CornerRadius = new(3) },
                Text(s.Name)
            }
        })]);
        return Stack(legend, plot, detail);
    }
}
