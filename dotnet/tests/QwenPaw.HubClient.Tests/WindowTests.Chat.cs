using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace QwenPaw.HubClient.Tests;

public sealed partial class WindowTests
{
    private sealed class ChatFixture(HttpMessageHandler control) : DelegatingHandler(control)
    {
        internal readonly TaskCompletionSource Headers = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Posted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource LoggedOut = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly List<string> Stops = [];
        internal int Posts;
        internal bool StallStop, RejectStatus;
        internal string? Authorization;
        private readonly Pipe _pipe = new();

        private static HttpResponseMessage Reply(object data) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var uri = request.RequestUri!;
            string path = uri.AbsolutePath;
            if (path.StartsWith("/api/auth/") || path.StartsWith("/api/hub/"))
            {
                var response = await base.SendAsync(request, token);
                if (path == "/api/auth/logout") LoggedOut.TrySetResult();
                return response;
            }
            var credential = request.Headers.Authorization?.Parameter;
            Assert.NotNull(credential);
            Authorization ??= credential;
            Assert.Equal(Authorization, credential);
            if (path == "/api/agents") return Reply(new { agents = new[] { new { id = "main", name = "Research" } } });
            Assert.Contains("agent_id=main", uri.Query);
            switch (path)
            {
                case "/api/chats":
                    return Reply(new[] { new { id = "previous", agent_id = "main", name = "Research notes" } });
                case "/api/chats/previous/messages":
                    bool prior = uri.Query.Contains("before=msg");
                    return Reply(new
                    {
                        messages = new[]
                        {
                            new { @object = "message", id = prior ? "prior" : "msg", role = "assistant", type = "message",
                                content = new[] { new { type = "text", text = prior ? "Earlier note" : "Latest note" } } }
                        },
                        has_more = !prior, next_before = prior ? null : "msg"
                    });
                case "/api/chats/previous/status":
                    if (RejectStatus) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    return Reply(new { status = "idle" });
                case "/api/console/chat":
                    Posts++;
                    var json = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
                    Assert.Equal("Summarize the team notes.", json.GetProperty("prompt").GetString());
                    Assert.False(json.TryGetProperty("user_id", out _));
                    Posted.TrySetResult();
                    await Headers.Task.WaitAsync(token);
                    var stream = new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StreamContent(_pipe.Reader.AsStream())
                    };
                    stream.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
                    stream.Headers.Add("X-QwenPaw-Run-Id", "observed");
                    stream.Headers.Add("X-QwenPaw-Chat-Id", "fresh");
                    await Emit(new { @object = "content", type = "text", msg_id = "a", text = "Draft", delta = true });
                    await Emit(new { @object = "content", type = "text", msg_id = "a", text = "A revised reply", delta = false });
                    return stream;
                case "/api/runs/observed/cancel":
                    Stops.Add(path);
                    if (StallStop) await Task.Delay(Timeout.Infinite, token);
                    await Emit(new { @object = "response", id = "observed", status = "cancelled", output = Array.Empty<object>() });
                    await _pipe.Writer.CompleteAsync();
                    return Reply(new { stopped = true });
                default: throw new InvalidOperationException("Unexpected API call.");
            }
        }

        private async Task Emit(object item) =>
            await _pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("data: " + JsonSerializer.Serialize(item) + "\n\n"));
    }

    private static bool HasLine(MemberChat chat, string text) =>
        chat.GetVisualDescendants().OfType<SelectableTextBlock>().Any(x => x.Text == text);

    private static async Task<MemberChat> OpenChat(HubWindow window)
    {
        Enter(window, "owner");
        await Until(() => Find<Button>(window, "ChatTab").IsEffectivelyVisible);
        Click(window, "ChatTab");
        var chat = Assert.IsType<MemberChat>(Find<ContentControl>(window, "Page").Content);
        await Until(() => Find<TextBox>(chat, "Composer").IsEnabled);
        return chat;
    }

    [AvaloniaTheory]
    [InlineData(true, 700)]
    [InlineData(false, 1280)]
    public async Task HistoryAndStreamRemainScopedAndStopTargetsOnlyTheObservedRun(bool earlyStop, int width)
    {
        await using var hub = new ControlFixture();
        var script = new ChatFixture(hub.Client());
        var window = new HubWindow(8000, () => script)
        {
            Width = width, Height = earlyStop ? 540 : 820,
            RequestedThemeVariant = earlyStop ? ThemeVariant.Dark : ThemeVariant.Light
        };
        window.Show();
        try
        {
            var chat = await OpenChat(window);
            await Draw(window, "chat-empty-" + width);
            Find<ListBox>(chat, "HistoryList").SelectedIndex = 0;
            await Until(() => HasLine(chat, "Latest note") && Find<Button>(chat, "Older").IsEnabled);
            Click(chat, "Older");
            await Until(() => HasLine(chat, "Earlier note") && Find<Button>(chat, "Latest").IsEnabled);
            var input = Find<TextBox>(chat, "Composer");
            Assert.False(input.IsEnabled);
            Click(chat, "Latest");
            await Until(() => HasLine(chat, "Latest note") && input.IsEnabled);
            input.Text = "Private draft";
            Click(chat, "NewButton");
            Assert.True(string.IsNullOrEmpty(input.Text));
            input.Focus();
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.Contains('\n', input.Text!);
            input.Text = "";
            window.KeyTextInput("Summarize the team notes.");
            Assert.Equal("Summarize the team notes.", input.Text);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await script.Posted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.True(Find<Button>(chat, "Stop").IsVisible);
            if (earlyStop) Click(chat, "Stop");
            script.Headers.SetResult();
            if (!earlyStop)
            {
                await Until(() => HasLine(chat, "A revised reply"));
                Assert.False(HasLine(chat, "Draft"));
                await Draw(window, "stream-" + width);
                Click(chat, "Stop");
            }
            await Until(() => !Find<Button>(chat, "Stop").IsVisible);
            Assert.Equal("/api/runs/observed/cancel", Assert.Single(script.Stops));
            Assert.Equal(1, script.Posts);
            Assert.Contains("stopped", Find<TextBlock>(chat, "Notice").Text);
            await Draw(window, "chat-" + width);
            input.Text = "Should be cleared";
            var logout = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Sign out");
            logout.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await script.LoggedOut.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.True(string.IsNullOrEmpty(input.Text));
            Assert.Empty(Find<StackPanel>(chat, "Messages").Children);
            Assert.Null(Find<ContentControl>(window, "Page").Content);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task FailedHistoryStatusRequiresRefreshBeforeSending()
    {
        await using var hub = new ControlFixture();
        var script = new ChatFixture(hub.Client()) { RejectStatus = true };
        var window = new HubWindow(8000, () => script);
        window.Show();
        try
        {
            var chat = await OpenChat(window);
            Find<ListBox>(chat, "HistoryList").SelectedIndex = 0;
            await Until(() => HasLine(chat, "Latest note") && Find<Button>(chat, "ReloadButton").IsEnabled);
            Assert.False(Find<TextBox>(chat, "Composer").IsEnabled);
            Assert.Contains("error", Find<TextBlock>(chat, "Notice").Classes);
            script.RejectStatus = false;
            Click(chat, "ReloadButton");
            await Until(() => HasLine(chat, "Latest note") && Find<TextBox>(chat, "Composer").IsEnabled);
            Assert.Equal(0, script.Posts);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task StalledStopOnSignOutStillRevokesTheServerSession()
    {
        await using var hub = new ControlFixture();
        var script = new ChatFixture(hub.Client()) { StallStop = true };
        var window = new HubWindow(8000, () => script);
        window.Show();
        try
        {
            var chat = await OpenChat(window);
            script.Headers.SetResult();
            Find<TextBox>(chat, "Composer").Text = "Summarize the team notes.";
            await Until(() => Find<Button>(chat, "Send").IsEnabled);
            Click(chat, "Send");
            await Until(() => HasLine(chat, "A revised reply"));
            var logout = window.GetVisualDescendants().OfType<Button>().Single(b => b.Content as string == "Sign out");
            logout.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Empty(Find<StackPanel>(chat, "Messages").Children);
            Assert.Null(Find<ContentControl>(window, "Page").Content);
            Assert.False(Find<ScrollViewer>(window, "SignInView").IsEnabled);
            await script.LoggedOut.Task.WaitAsync(TimeSpan.FromSeconds(8), Token);
            await Until(() => Find<ScrollViewer>(window, "SignInView").IsEnabled);
            Assert.Equal("/api/runs/observed/cancel", Assert.Single(script.Stops));
            Assert.Equal("Signed out.", Find<TextBlock>(window, "SignInNotice").Text);
            Assert.Throws<QwenPaw.Hub.HubException>(() =>
                hub.Hub.Accounts.Require(script.Authorization!, QwenPaw.Hub.HubScope.All));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task ClosingWithPendingHeadersDiscardsTheSessionWithoutGuessingARunId()
    {
        await using var hub = new ControlFixture();
        var script = new ChatFixture(hub.Client());
        var window = new HubWindow(8000, () => script);
        window.Show();
        try
        {
            var chat = await OpenChat(window);
            Find<TextBox>(chat, "Composer").Text = "Summarize the team notes.";
            await Until(() => Find<Button>(chat, "Send").IsEnabled);
            Click(chat, "Send");
            await script.Posted.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            window.Close();
            await script.LoggedOut.Task.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Empty(script.Stops);
            Assert.Equal(1, script.Posts);
            Assert.Empty(Find<StackPanel>(chat, "Messages").Children);
        }
        finally { if (window.IsVisible) window.Close(); }
    }
}
