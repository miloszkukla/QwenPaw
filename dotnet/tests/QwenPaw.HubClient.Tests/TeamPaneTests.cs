using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;

namespace QwenPaw.HubClient.Tests;

public sealed class TeamPaneTests
{
    private static readonly string Me = new('a', 32);
    private static readonly string Other = new('b', 32);
    private static readonly string Batch = new('c', 32);
    private static readonly string Code = new('F', 64);
    private const string Batches = "/api/hub/admin/invite-batches";
    private static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static object User(string id, string name, bool admin) =>
        new { user_id = id, username = name, is_admin = admin, disabled = false };

    private static object Runtime(string id, string state) =>
        new { user_id = id, profile_id = "profile", status = state, disabled = state == "disabled", leases = 0 };

    private static object Usage(string subject, int charged) => new
    {
        subject, period = "2026-04", token_limit = 500, inherits_budget = true, charged, actual = charged - 5,
        conservative = 5, reserved = 2, requests = 4, remaining = 498 - charged
    };

    private static object History(int id, bool revoked = false, bool used = false, bool expired = false) => new
    {
        batch_id = Batch, invitation_id = id.ToString("x32"), expires_at = DateTimeOffset.UtcNow.AddDays(expired ? -1 : 1),
        revoked, used_by = used ? Other : null, code = Code
    };

    private static object Created(int id, string code) => new
    {
        batch_id = Batch, invitation_id = id.ToString("x32"), expires_at = DateTimeOffset.UtcNow.AddDays(1), code
    };

    private sealed class Handler(bool admin) : HttpMessageHandler
    {
        public List<(string Route, string? Body)> Requests { get; } = [];
        public Queue<object?> Replies { get; } = new();
        public Func<CancellationToken, Task<object?>>? Delay { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/login")
                return Response(new
                {
                    token = new string('A', 64), scope = "all", user = User(Me, "Owner", admin),
                    expires_at = DateTimeOffset.UtcNow.AddDays(1)
                });
            Requests.Add(($"{request.Method} {request.RequestUri.PathAndQuery}",
                request.Content == null ? null : await request.Content.ReadAsStringAsync(token)));
            var reply = Delay != null ? await Delay(token) : Replies.Dequeue();
            return reply == null ? new HttpResponseMessage(HttpStatusCode.NoContent) : Response(reply);
        }

        private static HttpResponseMessage Response(object body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private sealed class Page(bool admin = true) : IDisposable
    {
        public Handler Handler { get; } = new(admin);
        public CancellationTokenSource Lifetime { get; } = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
        private readonly Window _window = new() { Width = 700, Height = 680 };
        private HubConnection? _connection;
        public TeamPane Pane { get; private set; } = null!;

        public async Task Open(bool invitations, params object[] responses)
        {
            foreach (var response in responses) Handler.Replies.Enqueue(response);
            _connection = new HubConnection("http://127.0.0.1:5321", Handler);
            await _connection.LoginAsync("Owner", "synthetic-password", TestToken);
            Pane = new TeamPane(_connection, invitations, Lifetime.Token);
            _window.Content = Pane;
            _window.Show();
            await Pane.RefreshAsync();
            _window.UpdateLayout();
        }

        public T? Find<T>(string id) where T : Control => Pane.GetLogicalDescendants().OfType<T>()
            .SingleOrDefault(item => AutomationProperties.GetAutomationId(item) == "team." + id);

        public T Get<T>(string id) where T : Control => Assert.IsType<T>(Find<T>(id));

        public string Labels() => string.Join("\n", Pane.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));

        public async Task Click(string id)
        {
            var button = Get<Button>(id);
            Assert.True(button.IsEffectivelyEnabled);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            while (!Get<Button>("refresh").IsEnabled) await Task.Delay(10, timeout.Token);
            _window.UpdateLayout();
        }

        public void Dispose()
        {
            Pane?.Dispose();
            _window.Close();
            _connection?.Dispose();
            Lifetime.Dispose();
        }
    }

    [AvaloniaFact]
    public async Task MemberSeesOnlyPersonalUsageAndControlsAndCanStartAndStop()
    {
        using var page = new Page(false);
        await page.Open(false, new { member = Usage(Me, 115), time_zone = "UTC", organization_blocked = true },
            Runtime(Me, "stopped"));
        Assert.Null(page.Find<ComboBox>("member"));
        Assert.Null(page.Find<Button>("runtime.disable"));
        Assert.Contains("organization has no tokens left", page.Labels());
        Assert.Contains("5 tokens charged conservatively", page.Labels());
        Assert.Equal(23.4, page.Get<ProgressBar>("budget").Value, precision: 1);
        Assert.Equal("Start runtime for Owner", AutomationProperties.GetName(page.Get<Button>("runtime.start")));
        page.Handler.Replies.Enqueue(Runtime(Me, "running"));
        await page.Click("runtime.start");
        Assert.Contains("Running", page.Labels());
        await page.Click("runtime.stop");
        Assert.Equal(3, page.Handler.Requests.Count);
        page.Handler.Replies.Enqueue(Runtime(Me, "stopped"));
        await page.Click("confirm");
        Assert.Contains("Stopped", page.Labels());
        Assert.Equal(["GET /api/hub/me/usage", "GET /api/hub/me/runtime", "POST /api/hub/me/runtime/start",
            "POST /api/hub/me/runtime/stop"], page.Handler.Requests.Select(r => r.Route));
    }

    [AvaloniaFact]
    public async Task AdminSelectionPairsUsageAndRuntimeByUserAndResetsPendingConfirmations()
    {
        using var page = new Page();
        await page.Open(false, new[] { User(Other, "Member", false), User(Me, "Owner", true) },
            new { members = new[] { Usage(Me, 42), Usage(Other, 213) }, time_zone = "UTC", organization = Usage("team", 255) },
            new[] { Runtime(Me, "running") });
        var picker = page.Get<ComboBox>("member");
        Assert.Equal(1, picker.SelectedIndex);
        Assert.Contains("Owner · Token usage", page.Labels());
        await page.Click("runtime.restart");
        var stale = page.Get<Button>("confirm");
        picker.SelectedIndex = 0;
        stale.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(3, page.Handler.Requests.Count);
        Assert.Contains("Member · Token usage", page.Labels());
        Assert.Contains("213", page.Labels());
        Assert.Contains("Not started", page.Labels());
        page.Handler.Replies.Enqueue(Runtime(Other, "running"));
        await page.Click("runtime.start");
        await page.Click("runtime.disable");
        await page.Click("cancel");
        Assert.Equal(4, page.Handler.Requests.Count);
        page.Handler.Replies.Enqueue(Runtime(Other, "disabled"));
        await page.Click("runtime.disable");
        await page.Click("confirm");
        picker.SelectedIndex = 1;
        picker.SelectedIndex = 0;
        Assert.Contains("Disabled", page.Labels());
        page.Handler.Replies.Enqueue(Runtime(Other, "stopped"));
        await page.Click("runtime.enable");
        string prefix = $"POST /api/hub/admin/users/{Other}/runtime/";
        Assert.Equal(["GET /api/hub/admin/users", "GET /api/hub/admin/usage", "GET /api/hub/runtimes",
            prefix + "start", prefix + "disable", prefix + "enable"], page.Handler.Requests.Select(r => r.Route));
    }

    [AvaloniaFact]
    public async Task MemberCannotRequestInvitationHistoryOrCreateCodes()
    {
        using var page = new Page(false);
        await page.Open(true);
        Assert.Empty(page.Handler.Requests);
        Assert.Contains("Only administrators", page.Labels());
        Assert.Null(page.Find<Button>("invites.create"));
    }

    [AvaloniaFact]
    public async Task CreationValidatesInputAndClearsSingleDisplayCodesOnHideAndDisposal()
    {
        using var page = new Page();
        await page.Open(true, (object)Array.Empty<object>());
        Assert.Contains("No invitations yet", page.Labels());
        var count = page.Get<TextBox>("invites.count");
        var hours = page.Get<TextBox>("invites.hours");
        Assert.Equal("Lifetime in hours", AutomationProperties.GetName(hours));
        count.Text = "101";
        await page.Click("invites.create");
        Assert.Contains("1 to 100", page.Labels());
        count.Text = "2";
        hours.Text = "2161";
        await page.Click("invites.create");
        Assert.Contains("1 to 2,160", page.Labels());
        Assert.Single(page.Handler.Requests);
        hours.Text = "48";
        string second = new('E', 64);
        page.Handler.Replies.Enqueue(new[] { Created(1, Code), Created(2, second) });
        await page.Click("invites.create");
        var request = page.Handler.Requests.Last();
        Assert.Equal("POST " + Batches, request.Route);
        var body = JsonElement.Parse(request.Body!);
        Assert.Equal(2, body.GetProperty("count").GetInt32());
        Assert.Equal(48, body.GetProperty("lifetime_hours").GetInt32());
        var shown = page.Get<TextBox>("invites.codes");
        Assert.True(shown.IsReadOnly);
        Assert.False(shown.IsUndoEnabled);
        Assert.Equal(Code + Environment.NewLine + second, shown.Text);
        Assert.DoesNotContain(Code, page.Labels());
        Assert.Contains("2 available", page.Labels());
        await page.Click("invites.hide");
        Assert.True(string.IsNullOrEmpty(shown.Text));
        Assert.Null(page.Find<TextBox>("invites.codes"));
        page.Handler.Replies.Enqueue(new[] { Created(3, second) });
        await page.Click("invites.create");
        var newCodes = page.Get<TextBox>("invites.codes");
        page.Pane.Dispose();
        Assert.True(string.IsNullOrEmpty(newCodes.Text));
        Assert.Null(page.Find<TextBox>("invites.codes"));
    }

    [AvaloniaFact]
    public async Task HistoryIgnoresUnexpectedCodeFieldsAndOnlyRevokesTheConfirmedBatch()
    {
        using var page = new Page();
        await page.Open(true, (object)new[] { History(1), History(2, true), History(3, used: true), History(4, expired: true) });
        Assert.Contains("1 available · 1 used · 1 revoked · 1 expired", page.Labels());
        Assert.DoesNotContain(Code, page.Labels());
        Assert.Null(page.Find<TextBox>("invites.codes"));
        string revoke = "invites.revoke." + Batch;
        await page.Click(revoke);
        Assert.Contains(Batch, AutomationProperties.GetHelpText(page.Get<Button>("confirm")));
        await page.Click("cancel");
        Assert.Single(page.Handler.Requests);
        await page.Click(revoke);
        page.Handler.Replies.Enqueue(null);
        await page.Click("confirm");
        Assert.Equal(["GET " + Batches, $"POST {Batches}/{Batch}/revoke"], page.Handler.Requests.Select(r => r.Route));
        Assert.Contains("0 available · 1 used · 3 revoked", page.Labels());
        Assert.Null(page.Find<Button>(revoke));
    }

    [AvaloniaFact]
    public async Task UnexpectedBatchIdentityIsRejectedWithoutRenderingDataOrSendingCommands()
    {
        using var page = new Page();
        await page.Open(true, (object)new[] { new { batch_id = "../" + Code, invitation_id = Me, expires_at = DateTimeOffset.UtcNow } });
        Assert.DoesNotContain(Code, page.Labels());
        Assert.Contains("error", page.Get<TextBlock>("notice").Classes);
        Assert.Null(page.Find<Button>("invites.create"));
        Assert.Single(page.Handler.Requests);
    }

    [AvaloniaFact]
    public async Task DisposingDuringCreationCancelsTheOnlyPostAndCannotRevealLateCodes()
    {
        using var page = new Page();
        await page.Open(true, (object)Array.Empty<object>());
        var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        page.Handler.Delay = token =>
        {
            started.TrySetResult(token);
            return release.Task;
        };
        var create = page.Get<Button>("invites.create");
        create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var pending = await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestToken);
        create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        page.Pane.Dispose();
        release.SetResult(new[] { Created(1, Code) });
        Assert.True(pending.IsCancellationRequested);
        await Task.Yield();
        Assert.Equal(2, page.Handler.Requests.Count);
        Assert.Null(page.Find<TextBox>("invites.codes"));
    }
}
