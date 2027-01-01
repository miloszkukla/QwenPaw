using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static MockLoop ApprovalLoop() => new()
    {
        Call = new("request", "check_private_totals", "{\"amount\":\"private value\"}")
    };

    private static async Task<ToolApproval> RequestAsync(PawHost host, string title)
    {
        var chat = host.CreateChat("default", title);
        var binding = new ToolBinding(new("check_private_totals", "Verify totals", "{}", true),
            (_, _) => throw new InvalidOperationException("The reminder cannot approve tools."));
        var run = host.Runtime.Start(chat.Id, "Read my private balance", options: new() { ScopedTools = [binding] });
        await UntilAsync(() => run.Snapshot.Approval != null);
        return Assert.IsType<ToolApproval>(run.Snapshot.Approval);
    }

    private static void Decline(PawHost host, ToolApproval request) =>
        Assert.True(host.Runtime.Decide(request.ChatId, request.RunId, request.Id, false));

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TrayReminderIsOptInAndOpensTheExactChatWithNoDecision(bool hidden)
    {
        await WithWindowAsync(async (window, host) =>
        {
            var reminders = window.Reminders;
            var request = await RequestAsync(host, "Private account");
            Assert.False(reminders.Enabled);
            window.Hide();
            reminders.Update(DateTimeOffset.UtcNow);
            Assert.Null(reminders.Notice);
            window.Restore();
            window.Model.Navigate("Settings");
            await DrawAsync(window, "tray-reminder-preference");
            var toggle = Element<CheckBox>(window, "ApprovalReminders");
            Assert.False(toggle.IsChecked);
            toggle.IsChecked = true;
            Assert.Equal("1", host.Store.Setting(ApprovalReminders.Setting));
            reminders.Update(DateTimeOffset.UtcNow);
            Assert.Null(reminders.Notice);

            if (hidden) window.Hide();
            else window.WindowState = WindowState.Minimized;
            reminders.Update(DateTimeOffset.UtcNow);
            var reminder = Assert.IsType<ApprovalNotice>(reminders.Notice);
            await DrawAsync(reminder, "tray-reminder");
            Assert.True(reminder.IsVisible);
            Assert.False(reminder.ShowActivated);
            Assert.False(reminder.ShowInTaskbar);
            Assert.Null(reminder.DataContext);
            Assert.Equal("QwenPaw", reminder.Title);
            var labels = reminder.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains(Loc.Get("Tray.ToolPending"), labels);
            Assert.DoesNotContain("private", string.Join(" ", labels), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(2, reminder.GetVisualDescendants().OfType<Button>().Count());
            var review = Element<Button>(reminder, "ReviewReminder");
            Assert.Equal(Loc.Get("Tray.Review"), review.Content);
            Press(review);
            Assert.True(window.IsVisible);
            Assert.Equal(WindowState.Normal, window.WindowState);
            Assert.Null(reminders.Notice);
            Assert.Equal(request.ChatId, window.Model.Chat?.Id);
            Assert.Equal(request, window.Model.Approval);
            Assert.Equal(request, host.Runtime.Find(request.ChatId)?.Snapshot.Approval);
            Decline(host, request);
            await UntilAsync(() => host.Runtime.Active.Count == 0);
        }, ApprovalLoop());
    }

    [AvaloniaFact]
    public async Task TrayReminderUsesTheSavedPreferenceTracksLanguageAndClosesWithTheDesktop()
    {
        await WithWindowAsync(async (window, host) =>
        {
            host.Store.SetSetting(ApprovalReminders.Setting, "1");
            var other = new MainWindow(host);
            var app = Assert.IsType<App>(Application.Current);
            string language = Loc.Language;
            try
            {
                var request = await RequestAsync(host, "First");
                var reminders = other.Reminders;
                Assert.True(reminders.Enabled);
                other.Show();
                other.Hide();
                await UntilAsync(() => reminders.Notice != null);
                var notice = Assert.IsType<ApprovalNotice>(reminders.Notice);
                foreach (var choice in Loc.Languages)
                {
                    app.SetLanguage(choice.Code);
                    await DrawAsync(notice, "tray-reminder-" + choice.Code);
                    var review = Element<Button>(notice, "ReviewReminder");
                    Assert.Equal(Loc.Get("Tray.Review"), review.Content);
                    Assert.Equal(Loc.Get("Navigation.Dismiss"), Element<Button>(notice, "DismissReminder").Content);
                    Assert.True(review.Bounds.Width > 0 && review.Bounds.Width <= notice.ClientSize.Width);
                }
                other.Close();
                Assert.Null(reminders.Notice);
                Assert.False(reminders.Enabled);
                Assert.False(notice.IsVisible);
                Assert.Equal(request, host.Runtime.Find(request.ChatId)?.Snapshot.Approval);
                Decline(host, request);
                await UntilAsync(() => host.Runtime.Active.Count == 0);
            }
            finally
            {
                app.SetLanguage(language);
                other.Close();
            }
        }, ApprovalLoop());
    }

    [AvaloniaFact]
    public async Task TrayReminderDismissalAndTimeoutNeverDecideOrRepeatARequest()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var first = await RequestAsync(host, "First");
            var second = await RequestAsync(host, "Second");
            var reminders = window.Reminders;
            reminders.Configure(true);
            window.Hide();
            var now = DateTimeOffset.UtcNow;
            reminders.Update(now);
            var popup = Assert.IsType<ApprovalNotice>(reminders.Notice);
            await DrawAsync(popup, "tray-reminder-dismiss");
            Press(Element<Button>(popup, "DismissReminder"));
            Assert.Null(reminders.Notice);
            reminders.Update(now);
            var another = Assert.IsType<ApprovalNotice>(reminders.Notice);
            Assert.NotSame(popup, another);
            reminders.Update(now.AddSeconds(16));
            Assert.Null(reminders.Notice);
            reminders.Update(now.AddSeconds(17));
            Assert.Null(reminders.Notice);
            Assert.False(window.IsVisible);
            Assert.Equal(first, host.Runtime.Find(first.ChatId)?.Snapshot.Approval);
            Assert.Equal(second, host.Runtime.Find(second.ChatId)?.Snapshot.Approval);
            Decline(host, first);
            Decline(host, second);
            await UntilAsync(() => host.Runtime.Active.Count == 0);
        }, ApprovalLoop());
    }

    [AvaloniaFact]
    public async Task TrayReminderStaleClickNeverOpensTheNextRequestAndOptingOutClosesThePopup()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var first = await RequestAsync(host, "First");
            var reminders = window.Reminders;
            reminders.Configure(true);
            window.Hide();
            reminders.Update(DateTimeOffset.UtcNow);
            var popup = Assert.IsType<ApprovalNotice>(reminders.Notice);
            await DrawAsync(popup, "tray-reminder-stale");
            var review = Element<Button>(popup, "ReviewReminder");
            var second = await RequestAsync(host, "Second");
            Decline(host, first);
            await UntilAsync(() => host.Runtime.Find(first.ChatId) == null);
            Press(review);
            Assert.False(window.IsVisible);
            Assert.Null(window.Model.Chat);
            reminders.Update(DateTimeOffset.UtcNow);
            var next = Assert.IsType<ApprovalNotice>(reminders.Notice);
            Assert.NotSame(popup, next);
            reminders.Configure(false);
            Assert.False(next.IsVisible);
            Assert.Null(reminders.Notice);
            Assert.False(reminders.Enabled);
            Assert.Null(host.Store.Setting(ApprovalReminders.Setting));
            Assert.Equal(second, host.Runtime.Find(second.ChatId)?.Snapshot.Approval);
            Decline(host, second);
            await UntilAsync(() => host.Runtime.Active.Count == 0);
        }, ApprovalLoop());
    }
}
