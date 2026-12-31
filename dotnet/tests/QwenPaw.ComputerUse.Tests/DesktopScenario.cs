using System.Text.Json;

namespace QwenPaw.ComputerUse.Tests;

internal sealed class DesktopScenario : IAsyncDisposable
{
    internal const string App = NativeTestStream.App;
    internal static readonly DesktopChat Scope = new("profile", "agent", NativeTestStream.Session,
        NativeTestStream.Turn, true, true);
    internal static readonly string Pin = new('A', 64);
    internal static CancellationToken Token => TestContext.Current.CancellationToken;
    internal readonly CancellationTokenSource ChatLifetime = CancellationTokenSource.CreateLinkedTokenSource(Token);
    internal readonly List<AppApproval> Decisions = [];
    internal readonly List<AppApproval> Launched = [];
    internal readonly ActionBudget Budget = new(TimeProvider.System);
    internal readonly ComputerUseController Owner;
    internal readonly TaskCompletionSource Waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal AppDecision Choice = AppDecision.AllowSession;
    internal TaskCompletionSource<AppDecision>? Pending;
    internal bool Active = true, FailExit, FailApproval;
    internal int Starts, Disposals;
    internal readonly TaskCompletionSource Disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal DesktopChat Chat = Scope;
    internal ComputerUseTurn Turn = null!;
    internal NativeTestStream Wire = null!;
    private int _reverse;

    internal DesktopScenario(bool enable = true, bool launch = false, AppLaunchHandler? handler = null,
        TimeSpan? cleanupTimeout = null)
    {
        Owner = new("profile", Pin, _ => Active, DecideAsync, handler ?? (launch ? Launch : null),
            StartAsync, TimeSpan.Zero, Budget, cleanupTimeout);
        if (!enable) return;
        Owner.SetEnabled(true);
        Owner.SetAgentEnabled("agent", true);
    }

    private ValueTask Launch(AppApproval app, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Launched.Add(app);
        return ValueTask.CompletedTask;
    }

    private ValueTask<AppDecision> DecideAsync(AppApproval request, CancellationToken ct)
    {
        Decisions.Add(request);
        Waiting.TrySetResult();
        if (FailApproval) throw new InvalidOperationException("private prompt failure");
        return Pending == null ? ValueTask.FromResult(Choice) : new(Pending.Task);
    }

    private Task<IHelperLease> StartAsync(CancellationToken ct)
    {
        Starts++;
        return Task.FromResult<IHelperLease>(new Lease(this, Wire));
    }

    private sealed class Lease(DesktopScenario fixture, NativeTestStream stream) : IHelperLease
    {
        public Stream Channel => stream;
        public string Capability => NativeTestStream.Capability;
        public void Abort() => stream.Dispose();

        public ValueTask DisposeAsync()
        {
            Abort();
            fixture.Disposals++;
            fixture.Disposed.TrySetResult();
            if (fixture.FailExit) throw new IOException("unconfirmed");
            return ValueTask.CompletedTask;
        }
    }

    internal void Begin(DesktopChat? scope = null)
    {
        Chat = scope ?? Scope;
        Wire = new();
        Turn = Owner.BeginTurn(Chat, ChatLifetime.Token);
    }

    internal Task<ComputerUseResult> Execute(object input) =>
        Turn.ExecuteAsync(JsonSerializer.SerializeToElement(input), Token);

    internal static async Task FailsAsync(string expected, Func<Task> action)
    {
        var ex = await Assert.ThrowsAsync<ComputerUseException>(action);
        Assert.Equal(expected, ex.Code);
    }

    internal static object Window(string app = App) => new { id = "11", app_id = app, title = "private document" };

    internal void Reply(JsonElement message, object result) =>
        Wire.Reply(new { request_id = NativeTestStream.Id(message), ok = true, result });

    internal async Task DiscoverAsync(bool catalog = false)
    {
        var call = Execute(new { action = catalog ? "list_apps" : "list_windows" });
        var hello = await Wire.SentAsync();
        Assert.Equal("hello", NativeTestStream.Id(hello));
        Assert.Equal(NativeTestStream.Capability, hello.GetProperty("params").GetProperty("capability").GetString());
        Reply(hello, new { protocol_version = 2 });
        var request = await Wire.SentAsync();
        var meta = request.GetProperty("meta");
        Assert.Equal(Chat.SessionId, meta.GetProperty("session_id").GetString());
        Assert.Equal(Chat.TurnId, meta.GetProperty("turn_id").GetString());
        var windows = new[] { Window() };
        if (catalog) Reply(request, new { apps = new[] { new { id = App, display_name = "Example", windows } } });
        else Reply(request, new { windows });
        var result = await call;
        Assert.Contains(App, result.Text);
        Assert.DoesNotContain("private document", result.Text);
        Assert.DoesNotContain(NativeTestStream.Capability, result.Text);
    }

    internal string Ask(string app = App)
    {
        string id = $"approval-{++_reverse}";
        Wire.Challenge(id, Chat.SessionId, Chat.TurnId, app: app, path: app[4..], deadline: 10000);
        return id;
    }

    internal static object Snapshot(string id = "private-observation", string app = App) => new
    {
        observation_id = id, window = Window(app),
        accessibility = new
        {
            available = true, focused_element = "ax-0 button",
            elements = new[] { new { id = "ax-0", role = "button", name = "Fixture" } }
        },
        screenshots = Array.Empty<object>()
    };

    internal Task<ComputerUseResult> Observe() => Execute(new { action = "observe_window", window_id = "11" });

    internal async Task<string> ObserveAsync()
    {
        var call = Observe();
        var request = await Wire.SentAsync();
        Assert.Equal("observe_window", request.GetProperty("method").GetString());
        string challenge = Ask();
        await Wire.DecisionAsync("allow", challenge);
        Reply(request, Snapshot());
        return Element(await call);
    }

    internal static string Element(ComputerUseResult result)
    {
        Assert.True(result.Success);
        Assert.DoesNotContain("ax-0", result.Text);
        Assert.DoesNotContain("observation", result.Text);
        using var doc = JsonDocument.Parse(result.Text);
        var tree = doc.RootElement.GetProperty("accessibility");
        string alias = tree.GetProperty("elements").GetString()!.Split(' ')[0];
        Assert.StartsWith(alias + " ", tree.GetProperty("focused_element").GetString());
        return alias;
    }

    public async ValueTask DisposeAsync()
    {
        await Owner.DisposeAsync();
        ChatLifetime.Dispose();
        Wire?.Dispose();
    }
}
