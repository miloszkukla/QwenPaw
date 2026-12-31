using System.Text.Json;

namespace QwenPaw.ComputerUse;

/// <summary>One non-transferable local chat turn. Expose only ExecuteAsync to the scoped tool.</summary>
public sealed class ComputerUseTurn : IAsyncDisposable
{
    private readonly ComputerUseController _owner;
    private readonly Func<CancellationToken, Task<IHelperLease>> _start;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly CancellationToken _lifetime;
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly DesktopTargets _targets = new();
    private CancellationTokenRegistration _chat;
    private volatile IHelperLease? _lease;
    private NativeProtocol? _protocol;
    private int _phase;
    private bool _exitUnconfirmed;
    private Task? _launchTask;
    private const int Active = 0, Finishing = 1, Aborting = 2, Closed = 3;

    internal ComputerUseTurn(ComputerUseController owner, DesktopChat chat, Func<CancellationToken, Task<IHelperLease>> start)
    {
        _owner = owner;
        _start = start;
        Chat = chat;
        _lifetime = _stop.Token;
    }

    internal void Attach(CancellationToken ct) =>
        _chat = ct.UnsafeRegister(static turn => ((ComputerUseTurn)turn!).Stop(), this);

    public DesktopChat Chat { get; }
    public bool IsStopped => Volatile.Read(ref _phase) != Active;
    public Task Completion => _completion.Task;

    private void CheckActive()
    {
        if (_owner.IsCurrent(this)) return;
        Stop();
        throw new ComputerUseException("turn_stopped");
    }

    public async Task<ComputerUseResult> ExecuteAsync(JsonElement input, CancellationToken ct = default)
    {
        var command = ToolAdapter.Parse(input);
        if (command.Method == "stop")
        {
            await StopAsync().ConfigureAwait(false);
            return ToolAdapter.Format(command, JsonSerializer.SerializeToElement(new { }));
        }
        CheckActive();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime, ct);
        var token = linked.Token;
        await _serial.WaitAsync(token).ConfigureAwait(false);
        try
        {
            // The serial lock can be released before linked cancellation callbacks reach the queue.
            _lifetime.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            CheckActive();
            using var interrupted = ct.UnsafeRegister(static turn => ((ComputerUseTurn)turn!).Stop(), this);
            _owner.Budget.Charge(command.Cost);
            var result = await ExecuteCoreAsync(command, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            CheckActive();
            return result;
        }
        catch (ComputerUseException error)
        {
            if (_lifetime.IsCancellationRequested && error.Code is "runtime_disconnected" or "turn_stopped")
                throw new OperationCanceledException(_lifetime);
            if (error.Code == "helper_exit_unconfirmed") _exitUnconfirmed = true;
            if (error.Code is "invalid_frame" or "protocol_mismatch" or "authentication_failed" or
                "runtime_disconnected" or "runtime_unavailable" or "request_timeout" or "frame_too_large" or
                "duplicate_request" or "helper_exit_unconfirmed")
                Stop();
            ct.ThrowIfCancellationRequested();
            throw;
        }
        catch (OperationCanceledException)
        {
            Stop();
            throw;
        }
        catch
        {
            Stop();
            throw new ComputerUseException("invalid_frame");
        }
        finally { _serial.Release(); }
    }

    private async Task<ComputerUseResult> ExecuteCoreAsync(ToolCommand command, CancellationToken ct)
    {
        if (command.Method == "wait")
        {
            int waited_ms = command.Parameters.GetProperty("wait_ms").GetInt32();
            await Task.Delay(waited_ms, ct).ConfigureAwait(false);
            return ToolAdapter.Format(command, JsonSerializer.SerializeToElement(new { waited_ms }));
        }
        if (command.Method == "launch_app") return await LaunchAsync(command, ct).ConfigureAwait(false);

        var (parameters, app, window) = _targets.Prepare(command);
        if (_protocol == null)
        {
            try
            {
                _lease = await _start(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                CheckActive();
                _protocol = new NativeProtocol(_lease.Channel, Chat.SessionId, Chat.TurnId);
                await _protocol.HelloAsync(_lease.Capability, ct).ConfigureAwait(false);
            }
            catch
            {
                Stop();
                throw;
            }
        }

        CheckActive();
        ct.ThrowIfCancellationRequested();
        var result = await _protocol.RequestAsync(command.Method, parameters, command.DeadlineMs,
            Approve, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        CheckActive();
        return _targets.Accept(command, result, app, window);

        ValueTask<bool> Approve(NativeApproval reverse, CancellationToken approvalToken)
        {
            if (app == null || reverse.AppId != app || ct.IsCancellationRequested || !_owner.IsCurrent(this))
                return ValueTask.FromResult(false);
            var request = new AppApproval(Chat, command.Action, reverse.AppId, reverse.DisplayName,
                reverse.Path, reverse.Risk, reverse.Warning);
            return _owner.DecideAsync(this, request, approvalToken);
        }
    }

    // The Rust helper would pass its private capability environment to a spawned application.
    // Instead require a separate host policy, an exact discovery match and fresh owner consent.
    private async Task<ComputerUseResult> LaunchAsync(ToolCommand command, CancellationToken ct)
    {
        var launch = _owner.Launch ?? throw new ComputerUseException("unsupported_operation");
        var app = _targets.Launch(Chat, command.Parameters.GetProperty("app").GetString()!);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            if (!await _owner.DecideAsync(this, app, deadline.Token).ConfigureAwait(false))
                throw new ComputerUseException("app_denied");
            CheckActive();
            deadline.Token.ThrowIfCancellationRequested();
            deadline.CancelAfter(command.DeadlineMs);
            _targets.Clear();
            var launchToken = deadline.Token;
            _launchTask = Task.Run(async () =>
            {
                CheckActive();
                launchToken.ThrowIfCancellationRequested();
                await launch(app, launchToken).ConfigureAwait(false);
            }, launchToken);
            await _launchTask.WaitAsync(launchToken).ConfigureAwait(false);
            _launchTask = null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ComputerUseException("request_timeout");
        }
        catch (ComputerUseException) when (_launchTask == null) { throw; }
        catch (OperationCanceledException) { throw; }
        catch
        {
            Stop();
            throw new ComputerUseException("launch_failed");
        }
        return ToolAdapter.Format(command, JsonSerializer.SerializeToElement(new
        {
            launched = true, app_id = app.AppId, requires_observe = true, next_action = "list_windows"
        }));
    }

    /// <summary>Fence queued work and interrupt the owned helper without waiting for the operation lock.</summary>
    public void Stop()
    {
        int prior;
        do
        {
            prior = Volatile.Read(ref _phase);
            if (prior >= Aborting) return;
        } while (Interlocked.CompareExchange(ref _phase, Aborting, prior) != prior);

        _ = _stop.CancelAsync();
        _lease?.Abort();
        if (prior == Active) _ = Task.Run(() => CloseAsync(false));
    }

    public Task StopAsync()
    {
        Stop();
        return Completion;
    }

    /// <summary>Release an idle turn gracefully. If an operation is pending, stop it immediately.</summary>
    public ValueTask DisposeAsync()
    {
        if (Interlocked.CompareExchange(ref _phase, Finishing, Active) == Active)
        {
            if (_serial.Wait(0)) _ = Task.Run(() => CloseAsync(true));
            else
            {
                Stop();
                _ = Task.Run(() => CloseAsync(false));
            }
        }
        return new(Completion);
    }

    private async Task CloseAsync(bool idle)
    {
        if (!idle) await _serial.WaitAsync().ConfigureAwait(false);
        if (idle && _protocol != null && Volatile.Read(ref _phase) == Finishing)
        {
            try
            {
                await _protocol.RequestAsync("end_turn", JsonSerializer.SerializeToElement(new { }), 2000,
                    static (_, _) => ValueTask.FromResult(false), _lifetime).ConfigureAwait(false);
            }
            catch { /* The lease still owns the child and will terminate it. */ }
        }
        _targets.Clear();
        _protocol = null;
        _chat.Unregister();
        // Stop already interrupted native work. Keep the desktop lease while the host settles its launch.
        bool late = false;
        if (_launchTask is { } launch)
        {
            if (!launch.IsCompleted)
            {
                await Task.WhenAny(launch, Task.Delay(_owner.LaunchCleanupTimeout)).ConfigureAwait(false);
                if (!launch.IsCompleted)
                {
                    late = true;
                    Finish("launch_cleanup_unconfirmed");
                }
            }
            await launch.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            _launchTask = null;
        }
        if (_lease is { } lease)
        {
            try { await lease.DisposeAsync().ConfigureAwait(false); }
            catch { _exitUnconfirmed = true; }
            _lease = null;
        }
        if (!late) Finish(_exitUnconfirmed ? "helper_exit_unconfirmed" : null);
    }

    private void Finish(string? failure)
    {
        Interlocked.Exchange(ref _phase, Closed);
        _ = _stop.CancelAsync();
        _serial.Release();
        _owner.Retire(this, failure);
        if (failure != null) _completion.TrySetException(new ComputerUseException(failure));
        else _completion.TrySetResult();
    }
}
