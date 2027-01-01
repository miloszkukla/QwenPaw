using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task ScrollFiltersSearchCompleteTurnsByUtcDayKindAndSession()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var day = new DateTimeOffset(2025, 6, 8, 1, 0, 0, TimeSpan.FromHours(2));
            var selected = host.CreateChat("default", "June travel");
            var earlier = host.CreateChat("default", "Itinerary");
            host.Store.Append(selected.Id, new(Role.User, "Other session") { CreatedAt = day });
            host.Store.Append(earlier.Id, new(Role.User, "Old request") { CreatedAt = day.AddDays(-1) });
            host.Store.Append(earlier.Id, new(Role.Assistant, "Old response") { CreatedAt = day.AddDays(-1) });
            host.Store.Append(earlier.Id, new(Role.User, "Day trip") { CreatedAt = day });
            host.Store.Append(earlier.Id, new(Role.Assistant, "Train at 09:30") { CreatedAt = day });
            host.Store.Append(earlier.Id, new(Role.User, "No response yet") { CreatedAt = day });
            window.Model.SelectChat(selected);
            window.Model.ToggleContextCommand.Execute(null);
            var panel = window.Model.Context;
            await panel.RecallCommand.ExecuteAsync("sessions");
            Assert.Contains(earlier.SessionId, panel.Results);
            var expander = Element<Expander>(window, "RecallFilters");
            expander.IsExpanded = true;
            window.UpdateLayout();
            Assert.False(Element<TextBox>(window, "RecallSource").IsVisible);
            Element<TextBox>(window, "RecallSession").Text = earlier.SessionId;
            await panel.RecallCommand.ExecuteAsync("session");
            Assert.Contains("Old request", panel.Results);
            Assert.Contains("Train at 09:30", panel.Results);
            Assert.DoesNotContain("Other session", panel.Results);
            await panel.RecallCommand.ExecuteAsync("agents");
            Assert.Contains("default · 1 session · 5 rows", panel.Results);
            Assert.DoesNotContain("June travel", panel.Results);
            Element<TextBox>(window, "RecallFrom").Text = "2025-06-07";
            Element<TextBox>(window, "RecallThrough").Text = "2025-06-07";
            Element<ComboBox>(window, "RecallKind").SelectedIndex = 1;
            await panel.RecallCommand.ExecuteAsync("search");
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Equal(1, panel.KindIndex);
            Assert.Contains("Day trip", panel.Results);
            Assert.Contains("Train at 09:30", panel.Results);
            Assert.DoesNotContain("Old response", panel.Results);
            Assert.DoesNotContain("No response yet", panel.Results);
            Assert.DoesNotContain("Other session", panel.Results);
            panel.Limit = 100;
            await DrawAsync(window, "recall-filters");
            await panel.RecallCommand.ExecuteAsync("sql");
            Assert.Contains("messages · 3", panel.Results);
            Assert.Contains("messages · 2", panel.Results);
            window.Model.SelectChat(earlier);
            Assert.Null(panel.Results);
            Assert.Equal("", panel.SessionId);
            Assert.Equal("", panel.FromDate);
            Assert.Equal("", panel.ThroughDate);
            Assert.Equal(0, panel.KindIndex);
        });
    }

    [AvaloniaFact]
    public async Task RecallCanSelectAnExactToolResultAndInvalidatesAPageAfterFilterEdits()
    {
        await WithWindowAsync(async (window, host) =>
        {
            new ScrollOptions(RecallPageBytes: 512).Save(host.Store, "default");
            var chat = host.CreateChat("default", "Workspace");
            foreach (var value in new[] { "First result", "Second result" })
            {
                host.Store.Append(chat.Id, new(Role.User, "Lookup " + new string('x', 900)));
                host.Store.Append(chat.Id, new(Role.Assistant, "", [new("reused", "read_file", "{}")]));
                host.Store.Append(chat.Id, new(Role.Tool, value, ToolCallId: "reused", ToolName: "read_file"));
                host.Store.Append(chat.Id, new(Role.Assistant, "Finished"));
            }
            window.Model.SelectChat(chat);
            var panel = window.Model.Context;
            panel.Search = "reused";
            panel.ResultSequence = host.Store.Rows(chat.Id)[2].Seq.ToString();
            await panel.RecallCommand.ExecuteAsync("tool");
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Contains("First result", panel.Results);
            Assert.DoesNotContain("Second result", panel.Results);
            panel.ClearFiltersCommand.Execute(null);
            Assert.Equal("", panel.ResultSequence);
            Assert.Equal("reused", panel.Search);
            await panel.RecallCommand.ExecuteAsync("tool");
            Assert.Contains("Second result", panel.Results);
            panel.Search = "Lookup";
            panel.Limit = 1;
            await panel.RecallCommand.ExecuteAsync("search");
            Assert.True(panel.More);
            string? firstPage = panel.Results;
            await panel.RecallCommand.ExecuteAsync("next");
            Assert.NotEqual(firstPage, panel.Results);
            Assert.True(panel.More);
            panel.KindIndex = 2;
            Assert.False(panel.More);
            panel.ClearFiltersCommand.Execute(null);
            Assert.Equal(10, panel.Limit);
            panel.ResultSequence = "-1";
            await panel.RecallCommand.ExecuteAsync("tool");
            Assert.True(window.Model.Error);
            Assert.Contains("positive", window.Model.Notice);
        });
    }

    [AvaloniaFact]
    public async Task WiderDesktopRecallRequiresAnExplicitScopeAndDoesNotWidenSql()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var selected = host.CreateChat("default", "Selected");
            host.Store.CreateAgent(host.CurrentAgent with { Id = "other", Name = "Another agent" });
            var other = host.CreateChat("other", "Other session");
            host.Store.Append(other.Id, new(Role.User, "Archived orange"));
            new ScrollOptions(AllowCrossAgentRecall: true).Save(host.Store, "default");
            window.Model.SelectChat(selected);
            var panel = window.Model.Context;
            Assert.True(panel.CanChooseSource);
            panel.Search = "orange";
            await panel.RecallCommand.ExecuteAsync("search");
            Assert.DoesNotContain("Archived orange", panel.Results);
            foreach (var scope in new[] { "*", "other" })
            {
                panel.SourceAgent = scope;
                await panel.RecallCommand.ExecuteAsync("search");
                Assert.Contains("Archived orange", panel.Results);
                Assert.Contains(other.SessionId, panel.Results);
            }
            await panel.RecallCommand.ExecuteAsync("sql");
            Assert.True(window.Model.Error);
            Assert.Contains("agent filter", window.Model.Notice);
            new ScrollOptions().Save(host.Store, "default");
            panel.Reload();
            Assert.False(panel.CanChooseSource);
            Assert.Equal("", panel.SourceAgent);
            Assert.Null(panel.Results);
        });
    }
}
