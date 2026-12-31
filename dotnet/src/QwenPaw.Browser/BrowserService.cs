using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;

namespace QwenPaw.Browser;

internal sealed record BrowserResult(object Data, Attachment[]? Attachments = null);

/// <summary>Host-owned opt-in, per-chat browser lifecycle and approval-gated tool registration.</summary>
public sealed class BrowserService : IAsyncDisposable
{
    private sealed class Slot
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly CancellationTokenSource Stop = new();
        internal BrowserSession? Session;
        internal volatile bool Paused;

        internal async Task ResetAsync()
        {
            var previous = Session;
            Session = null;
            Paused = false;
            if (previous != null)
                await previous.DisposeAsync().ConfigureAwait(false);
        }

        internal async Task RetireAsync()
        {
            await Stop.CancelAsync().ConfigureAwait(false);
            await Gate.WaitAsync().ConfigureAwait(false);
            try { await ResetAsync().ConfigureAwait(false); }
            finally { Gate.Release(); }
        }
    }

    private readonly object sync = new();
    private readonly Dictionary<string, BrowserPolicy> agents = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Agent, string Chat), Slot> sessions = new();
    private bool disposed;

    public static string? LocateExecutable() => ChromiumProcess.Locate();

    /// <summary>Register trusted host settings. Revoke the current grant before replacing it.</summary>
    public void Enable(string agentId, BrowserOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var policy = new BrowserPolicy(options ?? new());
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (agents.TryGetValue(agentId, out var existing))
            {
                if (options == null || existing.Matches(policy)) return;
                throw new InvalidOperationException("Disable the browser before changing this agent's policy.");
            }
            agents.Add(agentId, policy);
        }
    }

    public bool IsEnabled(string agentId)
    {
        lock (sync) return agents.ContainsKey(agentId);
    }

    /// <summary>Revokes outstanding bindings and stops all browser processes owned by the agent.</summary>
    public Task DisableAsync(string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        Slot[] removed;
        lock (sync)
        {
            agents.Remove(agentId);
            var keys = sessions.Keys.Where(key => key.Agent == agentId).ToArray();
            removed = keys.Select(key => sessions[key]).ToArray();
            foreach (var key in keys) sessions.Remove(key);
        }
        return Task.WhenAll(removed.Select(slot => slot.RetireAsync()));
    }

    public Task CloseAsync(string agentId, string chatId)
    {
        Slot? removed;
        lock (sync) sessions.Remove((agentId, chatId), out removed);
        return removed?.RetireAsync() ?? Task.CompletedTask;
    }

    /// <summary>Only a trusted host may end a human handoff and resume tool access.</summary>
    public bool Resume(string agentId, string chatId)
    {
        lock (sync)
        {
            if (!sessions.TryGetValue((agentId, chatId), out var slot) || !slot.Paused)
                return false;
            slot.Paused = false;
            return true;
        }
    }

    public Task<IReadOnlyList<ToolBinding>> BindToolsAsync(ChatSpec chat, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chat);
        ArgumentException.ThrowIfNullOrWhiteSpace(chat.Id);
        cancellationToken.ThrowIfCancellationRequested();
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!agents.TryGetValue(chat.AgentId, out var grant))
                return Task.FromResult<IReadOnlyList<ToolBinding>>([]);
            return Task.FromResult<IReadOnlyList<ToolBinding>>(
                [new ToolBinding(BrowserCommand.Definition, (call, token) => ExecuteAsync(chat, grant, call, token))]);
        }
    }

    private async Task<ChatMessage> ExecuteAsync(ChatSpec chat, BrowserPolicy grant, ToolCall call, CancellationToken token)
    {
        ChatMessage Error(string message) => new(Role.Tool, message, ToolCallId: call.Id,
            ToolName: BrowserCommand.Definition.Name, IsError: true);

        token.ThrowIfCancellationRequested();
        if (call.Name != BrowserCommand.Definition.Name)
            return Error("The browser binding only accepts the browser tool.");
        BrowserCommand command;
        try
        {
            command = BrowserCommand.Parse(call.Arguments);
            if (command.Url != null) grant.Navigation(command.Url);
        }
        catch (JsonException) { return Error("Use one structured browser command with supported arguments."); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or ArgumentException) { return Error(ex.Message); }

        Slot slot;
        lock (sync)
        {
            if (!agents.TryGetValue(chat.AgentId, out var current) || !ReferenceEquals(current, grant))
                return Error("This browser grant was revoked.");
            var key = (chat.AgentId, chat.Id);
            if (!sessions.TryGetValue(key, out slot!))
                sessions.Add(key, slot = new Slot());
        }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(slot.Stop.Token, token);
        try { await slot.Gate.WaitAsync(lifetime.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return Error("This browser session was closed.");
        }
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            lifetime.CancelAfter(Math.Min(grant.Options.TimeoutSeconds * 1000, command.TimeoutMs ?? int.MaxValue));
            BrowserResult result;
            if (command.Action == "close")
            {
                await slot.ResetAsync().ConfigureAwait(false);
                result = new(new { closed = true });
            }
            else if (slot.Paused)
            {
                return Error("The session is paused for a human. The host must resume or close it.");
            }
            else if (command.Action == "handoff")
            {
                slot.Paused = true;
                result = new(new { paused = true, reason = command.Query, headless = grant.Options.Headless });
            }
            else
            {
                if (slot.Session?.Closed == true)
                    await slot.ResetAsync().ConfigureAwait(false);
                if (slot.Session == null)
                {
                    if (command.Action is not ("open" or "new_tab" or "goto"))
                        return Error("Open a browser page first.");
                    slot.Session = await BrowserSession.StartAsync(grant, lifetime.Token).ConfigureAwait(false);
                }
                result = await slot.Session.RunAsync(command, lifetime.Token).ConfigureAwait(false);
            }
            lifetime.Token.ThrowIfCancellationRequested();
            return new(Role.Tool, JsonSerializer.Serialize(result.Data, BrowserCommand.Json),
                ToolCallId: call.Id, ToolName: call.Name, Attachments: result.Attachments);
        }
        catch (OperationCanceledException)
        {
            await slot.ResetAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return Error(slot.Stop.IsCancellationRequested ? "This browser session was closed."
                : "The action timed out and the browser session was closed.");
        }
        catch (Exception ex) when (ex is BrowserException or ArgumentException or UnauthorizedAccessException)
        {
            return Error(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException or
            KeyNotFoundException or System.ComponentModel.Win32Exception)
        {
            await slot.ResetAsync().ConfigureAwait(false);
            return Error("Browser unavailable. Check the local Chromium executable and sandbox, then open a fresh session.");
        }
        finally { slot.Gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        Slot[] removed;
        lock (sync)
        {
            disposed = true;
            agents.Clear();
            removed = sessions.Values.ToArray();
            sessions.Clear();
        }
        await Task.WhenAll(removed.Select(slot => slot.RetireAsync())).ConfigureAwait(false);
    }
}
