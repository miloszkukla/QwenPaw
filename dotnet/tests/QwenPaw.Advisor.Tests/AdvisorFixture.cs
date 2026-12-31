using System.Collections.Concurrent;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Advisor.Tests;

public abstract class AdvisorFixture
{
    protected const string TaskText = "Check monthly totals and explain the discrepancy.";
    protected static AdvisorOptions Enabled => new(Enabled: true);
    protected static AdvisorOptions Immediate => Enabled with
    {
        PlanEnabled = false,
        Intervention = new(ConsecutiveFailures: 1)
    };

    protected static ChatMessage User(string text = TaskText) => new(Role.User, text);
    protected static ChatMessage Failure(string id, string name = "read_file") =>
        new(Role.Tool, "No such item", ToolCallId: id, ToolName: name, IsError: true);

    protected static ToolCall Question(string question = "Which strategy should I use?") =>
        new("consult-call", "consult_advisor", JsonSerializer.Serialize(new { question }));

    protected static AdvisorSession Session(string agent = "analyst", string chat = "chat") =>
        new(agent, chat, clock: new RetryClock());

    protected sealed class Model(params string[] replies)
    {
        private int _calls;
        internal ConcurrentQueue<AdvisorRequest> Requests { get; } = new();
        internal Func<AdvisorRequest, CancellationToken, Task<AdvisorReply>>? Handler { get; set; }
        internal Task<AdvisorReply> Ask(AdvisorRequest request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Requests.Enqueue(request);
            int i = Interlocked.Increment(ref _calls) - 1;
            if (Handler != null)
                return Handler(request, token);
            string text = replies.Length == 0 ? "" : replies[Math.Min(i, replies.Length - 1)];
            if (text == "throw")
                throw new IOException("private-model-credential");
            return Task.FromResult(new AdvisorReply(text, new TokenUsage(10, 4, 1), "fixture"));
        }
    }

    protected sealed class RetryClock : TimeProvider
    {
        public ConcurrentQueue<TimeSpan> Pauses { get; } = new();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            if (dueTime.TotalSeconds is 2 or 4)
            {
                Pauses.Enqueue(dueTime);
                dueTime = TimeSpan.Zero;
            }
            return TimeProvider.System.CreateTimer(callback, state, dueTime, period);
        }
    }
}