using System.Runtime.CompilerServices;
using QwenPaw.Core;
using QwenPaw.Runtime;

[assembly: InternalsVisibleTo("QwenPaw.Acp.Tests")]

namespace QwenPaw.Acp;

/// <summary>Owner-scoped ACP processes. Each (local chat, runner) receives a distinct process and session.</summary>
public sealed partial class AcpDelegation : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly string _agentId;
    private readonly Dictionary<string, AcpRunner> _runners;
    private readonly Dictionary<string, Scope> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Chat, string Runner), Conversation> _sessions = [];
    private readonly Func<AcpLaunch, CancellationToken, Action<string[]>, Task<AcpClient>> _launch;
    private readonly int _maxSessions;
    private readonly TimeSpan _idleTimeout;
    private readonly PeriodicTimer _timer;
    private readonly Task _reaper;
    private Task? _shutdown;
    private sealed record Scope(string Id, string StorageId, string SessionId);

    public AcpDelegation(string agentId, IReadOnlyList<AcpRunner> runners, int maxSessions = 8, TimeSpan? idleTimeout = null)
        : this(agentId, runners, AcpClient.StartProcessAsync, maxSessions, idleTimeout) { }

    internal AcpDelegation(string agentId, IReadOnlyList<AcpRunner> runners,
        Func<AcpLaunch, CancellationToken, Action<string[]>, Task<AcpClient>> launch, int maxSessions = 8, TimeSpan? idleTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(runners);
        if (runners.Count is < 1 or > 32 || runners.Any(r => r == null) ||
            runners.Select(r => r.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != runners.Count)
            throw new ArgumentException("Choose 1–32 uniquely named ACP runners.", nameof(runners));
        if (maxSessions is < 1 or > 32)
            throw new ArgumentOutOfRangeException(nameof(maxSessions));
        _idleTimeout = idleTimeout ?? TimeSpan.FromMinutes(30);
        if (_idleTimeout < TimeSpan.FromSeconds(1) || _idleTimeout > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(idleTimeout));

        _agentId = agentId;
        _runners = runners.Select(r => r.Validate()).OrderBy(r => r.Name, StringComparer.Ordinal)
            .ToDictionary(r => r.Name, StringComparer.Ordinal);
        _launch = launch;
        _maxSessions = maxSessions;
        _timer = new(TimeSpan.FromSeconds(Math.Clamp(_idleTimeout.TotalSeconds / 2, 1, 60)));
        _reaper = ReapAsync();
    }

    private bool IsLocal(ChatSpec chat) => chat is { Channel: "console", Source: "chat", UserId: "local", Archived: false }
        && chat.AgentId == _agentId && !string.IsNullOrWhiteSpace(chat.Id) && !string.IsNullOrWhiteSpace(chat.StorageId)
        && !string.IsNullOrWhiteSpace(chat.SessionId);

    public ToolBinding Bind(ChatSpec chat)
    {
        if (!IsLocal(chat))
            throw new ArgumentException("ACP delegation requires this agent's active local chat.", nameof(chat));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_shutdown != null, this);
            var identity = new Scope(chat.Id, chat.StorageId, chat.SessionId);
            if (!_bindings.TryGetValue(chat.Id, out var scope))
                _bindings.Add(chat.Id, scope = identity);
            else if (scope != identity)
                throw new InvalidOperationException("Close this chat's existing ACP bindings before replacing it.");

            return new(Definition, (call, token) => ExecuteAsync(scope, call, token))
            {
                Delegates = true,
                Review = call => Review(scope, call)
            };
        }
    }

    /// <summary>Provide the real external tool details to the owner before approving a response.</summary>
    public ToolReview Review(ChatSpec chat, ToolCall call)
    {
        lock (_gate)
        {
            if (!IsLocal(chat) || !_bindings.TryGetValue(chat.Id, out var scope) ||
                scope.StorageId != chat.StorageId || scope.SessionId != chat.SessionId)
                return new(true, "ACP delegation is unavailable for this chat.");
            return ReviewLocked(scope, Command.Parse(call));
        }
    }

    private ToolReview Review(Scope scope, ToolCall call)
    {
        var command = Command.Parse(call);
        lock (_gate)
            return ReviewLocked(scope, command);
    }

    private ToolReview ReviewLocked(Scope scope, Command? command)
    {
        if (_shutdown != null || !ReferenceEquals(_bindings.GetValueOrDefault(scope.Id), scope))
            return new(true, "This ACP binding is closed.");
        if (command == null)
            return new(true, "Invalid delegation action or parameters. Use list or status to inspect available runners.");
        if (command.Runner == "")
            return new();
        if (!_runners.TryGetValue(command.Runner, out var runner))
            return new(true, "Choose a configured runner from list.");
        if (command.Seconds > runner.MaxRuntimeSeconds)
            return new(true, "The requested deadline exceeds the runner limit.");

        var session = _sessions.GetValueOrDefault((scope.Id, command.Runner));
        if (session != null && !ReferenceEquals(session.Scope, scope))
            return new(true, "A previous ACP binding is closing.");
        if (command.Action is "status" or "close")
            return new();
        if (session?.Closing != null)
            return new(true, "The ACP session is closing.");
        if (command.Action == "start")
        {
            if (session != null) return new(true, "This runner is already open. Use message or close.");
            if (_sessions.Count >= _maxSessions)
                return new(true, "The ACP session limit has been reached. Close an idle runner.");
            return new(Message: $"Start the configured {runner.Name} process with your operating system permissions.");
        }
        if (session == null)
            return new(true, "Start this runner in the current chat first.");
        if (command.Action == "cancel")
            return session.Turn == null ? new(true, "No ACP turn is running.") : new();
        if (session.Client is { IsConnected: false })
            return new(true, "The ACP agent disconnected. Close the session and start again.");
        if (command.Action == "respond")
            return ReviewPermission(session, command);
        return session.Turn != null ? new(true, "This runner is busy. Check status, respond or cancel.")
            : new(Message: $"Send this message to {runner.Name}, running with your operating system permissions.");
    }

    private async Task<ChatMessage> ExecuteAsync(Scope scope, ToolCall call, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var command = Command.Parse(call);
        Task<Reply> response;
        Turn? turn = null;
        lock (_gate)
        {
            var review = ReviewLocked(scope, command);
            if (review.Blocked || command == null)
                return new Reply(review.Message!, true).For(call);
            token.ThrowIfCancellationRequested();
            if (command.Runner == "")
                return Reply.Data(new { runners = Summaries(scope) }).For(call);

            var key = (scope.Id, command.Runner);
            var session = _sessions.GetValueOrDefault(key);
            if (command.Action == "status")
                return Snapshot(session, command.Runner).For(call);
            if (command.Action == "close")
                response = CloseLocked(session, command.Runner);
            else if (command.Action == "cancel")
            {
                var active = session!.Turn!;
                CancelLocked(active);
                response = active.Finished.Task;
            }
            else
            {
                if (command.Action == "start")
                {
                    session = new(scope, _runners[command.Runner]);
                    _sessions.Add(key, session);
                }
                turn = command.Action == "respond" ? RespondLocked(session!, command) : StartLocked(session!, command);
                response = turn.Next.Task;
            }
        }

        try
        {
            return (await response.WaitAsync(token).ConfigureAwait(false)).For(call);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (turn != null)
            {
                lock (_gate)
                    CancelLocked(turn);
                await turn.Finished.Task.ConfigureAwait(false);
            }
            throw;
        }
    }
}