namespace QwenPaw.ComputerUse;

/// <summary>One protected local profile. Keep this object and all policy methods outside the tool surface.</summary>
public sealed class ComputerUseController : IAsyncDisposable
{
    private readonly Lock _gate = new();
    private readonly string _profile;
    private readonly string _pin;
    private readonly HashSet<string> _enabledAgents = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Agent, string Session, string App), bool> _session = [];
    private readonly Dictionary<(string Agent, string App), AppGrant> _saved = [];
    private readonly Func<DesktopChat, bool> _activeChat;
    private readonly AppApprovalHandler _approve;
    private readonly TimeSpan _settle;
    private readonly Func<CancellationToken, Task<IHelperLease>> _start;
    private ComputerUseTurn? _active;
    private DesktopChat? _lastTurn;
    private bool _enabled, _disposed;
    private string? _blocked;
    internal readonly TimeSpan LaunchCleanupTimeout;
    internal readonly AppLaunchHandler? Launch;
    internal readonly ActionBudget Budget;

    public ComputerUseController(string profileId, string helperExecutable, string helperSha256,
        Func<DesktopChat, bool> isActiveLocalChat, AppApprovalHandler approve, AppLaunchHandler? launch = null)
        : this(profileId, helperSha256, isActiveLocalChat, approve, launch,
            ct => HelperProcess.StartAsync(helperExecutable, helperSha256, ct),
            TimeSpan.FromMilliseconds(800), ActionBudget.Shared)
    {
        if (!Path.IsPathFullyQualified(helperExecutable))
            throw new ArgumentException("Select the absolute helper path.", nameof(helperExecutable));
    }

    internal ComputerUseController(string profileId, string helperSha256, Func<DesktopChat, bool> isActiveLocalChat,
        AppApprovalHandler approve, AppLaunchHandler? launch, Func<CancellationToken, Task<IHelperLease>> start,
        TimeSpan settle, ActionBudget budget, TimeSpan? launchCleanupTimeout = null)
    {
        if (!ValidId(profileId)) throw new ArgumentException("A profile ID is required.", nameof(profileId));
        if (helperSha256 is not { Length: 64 } || !helperSha256.All(char.IsAsciiHexDigit))
            throw new ArgumentException("Supply the trusted SHA-256 digest.", nameof(helperSha256));
        _profile = profileId;
        _pin = helperSha256.ToUpperInvariant();
        _activeChat = isActiveLocalChat ?? throw new ArgumentNullException(nameof(isActiveLocalChat));
        _approve = approve ?? throw new ArgumentNullException(nameof(approve));
        Launch = launch;
        _start = start;
        _settle = settle;
        Budget = budget;
        LaunchCleanupTimeout = launchCleanupTimeout ?? TimeSpan.FromSeconds(5);
    }

    public static bool PlatformSupported => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
    public bool Enabled { get { lock (_gate) return _enabled; } }
    public bool HasActiveTurn { get { lock (_gate) return _active is { IsStopped: false }; } }

    private static bool ValidId(string? id) => id is { Length: > 0 and <= 256 } &&
        !string.IsNullOrWhiteSpace(id) && !id.Any(char.IsControl) && id == id.Trim();

    public void SetEnabled(bool enabled)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _enabled = enabled;
            if (enabled) return;
            _session.Clear();
            _active?.Stop();
        }
    }

    public void SetAgentEnabled(string agentId, bool enabled)
    {
        if (!ValidId(agentId)) throw new ArgumentException("An agent ID is required.", nameof(agentId));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (enabled) _enabledAgents.Add(agentId);
            else
            {
                _enabledAgents.Remove(agentId);
                foreach (var key in _session.Keys.Where(k => k.Agent == agentId).ToArray()) _session.Remove(key);
                if (_active?.Chat.AgentId == agentId) _active.Stop();
            }
        }
    }

    private bool IsLocal(DesktopChat chat)
    {
        try { return _activeChat(chat); }
        catch { return false; }
    }

    public ComputerUseTurn BeginTurn(DesktopChat chat, CancellationToken chatLifetime)
    {
        ArgumentNullException.ThrowIfNull(chat);
        chatLifetime.ThrowIfCancellationRequested();
        if (!chatLifetime.CanBeCanceled || !chat.IsLocalDesktop || !chat.OwnerInitiated ||
            chat.ProfileId != _profile || !ValidId(chat.AgentId) || !ValidId(chat.SessionId) ||
            !ValidId(chat.TurnId) || !IsLocal(chat))
            throw new ComputerUseException("local_chat_required");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_blocked != null) throw new ComputerUseException(_blocked);
            if (!_enabled || !_enabledAgents.Contains(chat.AgentId)) throw new ComputerUseException("feature_disabled");
            if (_active != null) throw new ComputerUseException("desktop_busy");
            if (chat == _lastTurn) throw new ComputerUseException("turn_stopped");
            _lastTurn = chat;
            _active = new ComputerUseTurn(this, chat, _start);
            _active.Attach(chatLifetime);
            return _active;
        }
    }

    internal bool IsCurrent(ComputerUseTurn turn)
    {
        if (turn.IsStopped || !IsLocal(turn.Chat)) return false;
        lock (_gate) return IsCurrentLocked(turn);
    }

    private bool IsCurrentLocked(ComputerUseTurn turn) => !_disposed && _enabled && _active == turn &&
        !turn.IsStopped && _enabledAgents.Contains(turn.Chat.AgentId);

    internal void Retire(ComputerUseTurn turn, string? failure)
    {
        lock (_gate)
        {
            _blocked ??= failure;
            if (_active == turn) _active = null;
        }
    }

    public Task StopAsync()
    {
        lock (_gate)
        {
            if (_blocked != null) return Task.FromException(new ComputerUseException(_blocked));
            return _active?.StopAsync() ?? Task.CompletedTask;
        }
    }

    public void EndSession(string agentId, string sessionId)
    {
        lock (_gate)
        {
            foreach (var key in _session.Keys.Where(k => k.Agent == agentId && k.Session == sessionId).ToArray())
                _session.Remove(key);
            if (_active?.Chat is { } chat && chat.AgentId == agentId && chat.SessionId == sessionId) _active.Stop();
        }
    }

    public IReadOnlyList<AppGrant> SavedApplications
    {
        get { lock (_gate) return _saved.Values.ToArray(); }
    }

    /// <summary>Import only records from the owner's authenticated policy store before starting a turn.</summary>
    public void RestoreGrant(AppGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        if (grant.ProfileId != _profile || grant.HelperSha256 != _pin || !ValidId(grant.AgentId) ||
            !AppIdentity.Valid(grant.AppId, grant.DisplayName))
            throw new ComputerUseException("invalid_grant");
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_active != null) throw new ComputerUseException("desktop_busy");
            _saved[(grant.AgentId, grant.AppId)] = grant;
        }
    }

    /// <summary>Also interrupt any pending decision, which could otherwise restore the revoked permission.</summary>
    public void RevokeApplication(string appId)
    {
        lock (_gate)
        {
            foreach (var key in _saved.Keys.Where(k => k.App == appId).ToArray()) _saved.Remove(key);
            foreach (var key in _session.Keys.Where(k => k.App == appId).ToArray()) _session.Remove(key);
            _active?.Stop();
        }
    }

    internal async ValueTask<bool> DecideAsync(ComputerUseTurn turn, AppApproval request, CancellationToken ct)
    {
        if (!AppIdentity.Valid(request.AppId, request.DisplayName) || !IsCurrent(turn)) return false;
        var chat = turn.Chat;
        var session = (chat.AgentId, chat.SessionId, request.AppId);
        var app = (chat.AgentId, request.AppId);
        lock (_gate)
        {
            if (!IsCurrentLocked(turn) || ct.IsCancellationRequested) return false;
            if (_session.TryGetValue(session, out bool known) && (!known || request.Action != "launch_app"))
                return known;
            if (request.Action != "launch_app" && _saved.ContainsKey(app)) return true;
        }

        AppDecision choice;
        try
        {
            choice = await _approve(request, ct).AsTask().WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { return false; }
        bool allow = choice is AppDecision.AllowOnce or AppDecision.AllowSession or AppDecision.AllowAlways;
        if (allow) await Task.Delay(_settle, ct).ConfigureAwait(false);
        if (!IsCurrent(turn)) return false;
        lock (_gate)
        {
            if (!IsCurrentLocked(turn) || ct.IsCancellationRequested) return false;
            if (request.Action == "launch_app") return allow;
            if (choice == AppDecision.AllowAlways)
                _saved[app] = new(_profile, chat.AgentId, _pin, request.AppId, request.DisplayName);
            else if (choice is AppDecision.AllowSession or AppDecision.Deny)
                _session[session] = allow;
            return allow;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            _disposed = true;
            _enabled = false;
            _session.Clear();
            return new(_active?.StopAsync() ?? Task.CompletedTask);
        }
    }
}

internal sealed class ActionBudget(TimeProvider clock)
{
    internal static readonly ActionBudget Shared = new(TimeProvider.System);
    private readonly Queue<long> _times = new();

    internal void Charge(int cost)
    {
        lock (_times)
        {
            long now = clock.GetTimestamp();
            while (_times.TryPeek(out long oldest) && clock.GetElapsedTime(oldest, now) >= TimeSpan.FromMinutes(1))
                _times.Dequeue();
            if (cost < 1 || cost > 60 - _times.Count) throw new ComputerUseException("rate_limited");
            for (int i = 0; i < cost; i++) _times.Enqueue(now);
        }
    }
}
