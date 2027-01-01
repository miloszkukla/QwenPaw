using System.Runtime.CompilerServices;
using QwenPaw.Core;

namespace QwenPaw.ModelChecks.Tests;

internal sealed class ProbeFixture : IAgentLoop
{
    internal static readonly ProviderProfile Model = new("probe-fixture", "Display Only", ProviderKind.OpenAI,
        "https://provider.invalid/v1", "fixture-1");
    internal static readonly ToolCall ExpectedCall = new("call1", "qwenpaw_probe", """{"code":"PAW_42"}""");
    internal const string StructuredAnswer = """{"count":2,"code":"PAW_42"}""";
    internal const string Sensitive = "fixture-secret-never-return";
    internal readonly List<TurnRequest> Requests = [];
    internal readonly List<ModelObservation> Observations = [];
    internal readonly FakeClock Time = new();
    internal int Completed;

    internal Func<ModelProbe, ExecuteTool, CancellationToken, Task<TurnEvent[]>> Reply =
        (kind, _, _) => Task.FromResult(Success(kind));

    internal static TurnEvent Answer(string text, ToolCall[]? calls = null) =>
        new(TurnEventKind.Message, Message: new(Role.Assistant, text, calls));
    internal static TurnEvent Count(int input = 5, int output = 3, int cached = 2) =>
        new(TurnEventKind.Usage, Usage: new(input, output, cached));

    internal static TurnEvent[] Success(ModelProbe kind) =>
    [
        new(TurnEventKind.Status, Sensitive),
        new(TurnEventKind.Reasoning, Sensitive),
        Count(),
        kind switch
        {
            ModelProbe.Tools => Answer("", [ExpectedCall]),
            ModelProbe.Image => Answer("red"),
            ModelProbe.Video => Answer("blue"),
            ModelProbe.Structured => Answer(StructuredAnswer),
            _ => Answer("OK")
        }
    ];

    internal static ModelProbe Kind(TurnRequest request)
    {
        if (request.Tools.Count > 0) return ModelProbe.Tools;
        if (request.History[0].Attachments is [{ MediaType: "video/mp4" }]) return ModelProbe.Video;
        if (request.History[0].Attachments != null) return ModelProbe.Image;
        if (request.History[0].Text.Contains("JSON", StringComparison.Ordinal)) return ModelProbe.Structured;
        return ModelProbe.Text;
    }

    internal Task<ModelReport> Check(ModelProbe selection = ModelProbe.All, ProviderProfile? provider = null,
        string? agentId = null, CancellationToken token = default) =>
        new ModelChecker(this, agentId, Time).CheckAsync(provider ?? Model, selection,
            progress: Observations.Add, cancellationToken: token);

    public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Capability checks must not silently list models.");

    public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        Requests.Add(request);
        var events = await Reply(Kind(request), execute, cancellationToken);
        foreach (var ev in events)
        {
            Time.Advance(10);
            yield return ev;
        }
        Completed++;
        Time.Advance(5);
    }

    internal sealed class FakeClock : TimeProvider
    {
        private long _time;
        private Timer? _timer;
        internal static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch.AddDays(20000);
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _time);
        public override DateTimeOffset GetUtcNow() => Start.AddMilliseconds(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            _timer = new Timer(callback, state, GetTimestamp() + (long)dueTime.TotalMilliseconds);

        internal void Advance(int milliseconds)
        {
            long now = Interlocked.Add(ref _time, milliseconds);
            _timer?.Tick(now);
        }

        private sealed class Timer(TimerCallback callback, object? state, long due) : ITimer
        {
            private int _stopped;
            public void Tick(long now)
            {
                if (now >= due && Interlocked.Exchange(ref _stopped, 1) == 0) callback(state);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
            public void Dispose() => Interlocked.Exchange(ref _stopped, 1);
            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}