using System.Runtime.ExceptionServices;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Acp;

public sealed partial class AcpClient
{
    /// <summary>Receives all notifications, including session state changes outside a prompt.</summary>
    public event Action<AcpUpdate>? SessionUpdated;

    public Task<AcpPromptResult> PromptAsync(string sessionId, string prompt, Action<AcpUpdate>? onUpdate = null,
        Func<AcpPermission, CancellationToken, Task<string?>>? onPermission = null,
        CancellationToken cancellationToken = default) =>
        PromptWithFilesAsync(sessionId, prompt, [], onUpdate, onPermission, cancellationToken);

    public async Task<AcpPromptResult> PromptWithFilesAsync(string sessionId, string prompt, IReadOnlyList<Attachment> files,
        Action<AcpUpdate>? onUpdate = null, Func<AcpPermission, CancellationToken, Task<string?>>? onPermission = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var blocks = new List<object>();
        if (prompt.Length > 0)
            blocks.Add(new { type = "text", text = prompt });
        foreach (var file in files)
        {
            bool supported = file.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) ? Capabilities.Images
                : file.MediaType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) ? Capabilities.Audio
                : Capabilities.EmbeddedContext;
            if (!supported)
                throw new NotSupportedException("The agent does not accept this attachment type.");
            blocks.Add(PromptBlocks.Media(file));
        }
        if (blocks.Count == 0)
            throw AcpException.Invalid();

        using var turn = new PendingTurn(onUpdate, onPermission, _stop.Token);
        if (!_turns.TryAdd(sessionId, turn))
            throw AcpException.Busy();
        try
        {
            var task = _peer.CallAsync("session/prompt", new { sessionId, prompt = blocks }, _stop.Token);
            JsonElement response;
            try
            {
                response = await task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Drain the cancelled turn before allowing another prompt on the same session.
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try
                {
                    await CancelAsync(sessionId, grace.Token).ConfigureAwait(false);
                    await task.WaitAsync(grace.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is AcpException or IOException or OperationCanceledException)
                {
                    if (!task.IsCompleted)
                        await _stop.CancelAsync().ConfigureAwait(false);
                }
                throw;
            }
            turn.ThrowIfFailed();
            return new(response.Required("stopReason"), response);
        }
        finally
        {
            _turns.TryRemove(sessionId, out _);
        }
    }

    public async Task CancelAsync(string sessionId, CancellationToken cancellationToken = default)
    {
        _turns.TryGetValue(sessionId, out var turn);
        try
        {
            await _peer.NotifyAsync("session/cancel", new { sessionId }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            turn?.Cancel();
        }
    }

    private async Task<object?> HandleAsync(string method, JsonElement args, bool notification, CancellationToken token)
    {
        if (notification && method == "session/update")
        {
            var session = args.Required("sessionId");
            var item = args.Field("update");
            var update = new AcpUpdate(session, item.Required("sessionUpdate"), item.Field("content").Text("text"),
                item.Text("toolCallId"), item.Text("title"), item.Text("status"), item);
            if (_turns.TryGetValue(session, out var turn))
                turn.Record(update);
            SessionUpdated?.Invoke(update);
            return null;
        }
        if (notification)
            return null;
        if (method != "session/request_permission")
            throw AcpException.Missing();
        var id = args.Required("sessionId");
        if (_turns.TryGetValue(id, out var pending) && await pending.AskAsync(id, args).ConfigureAwait(false) is { } optionId)
            return new { outcome = new { outcome = "selected", optionId } };
        return new { outcome = new { outcome = "cancelled" } };
    }

    private sealed class PendingTurn(Action<AcpUpdate>? update,
        Func<AcpPermission, CancellationToken, Task<string?>>? permission, CancellationToken lifetime) : IDisposable
    {
        private readonly CancellationTokenSource _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        private readonly Dictionary<string, Tool> _tools = [];
        private ExceptionDispatchInfo? _failure;
        private sealed record Tool(string? Title, string? Kind, JsonElement? Input);

        internal void Record(AcpUpdate item)
        {
            if (item.Kind is "tool_call" or "tool_call_update" && item.ToolCallId is { } id)
            {
                var old = _tools.GetValueOrDefault(id);
                _tools[id] = new(item.Title ?? old?.Title, item.Raw.Text("kind") ?? old?.Kind,
                    item.Raw.Field("rawInput") is { ValueKind: not JsonValueKind.Undefined } value ? value : old?.Input);
            }
            if (_failure == null)
            {
                try { update?.Invoke(item); }
                catch (Exception ex)
                {
                    _failure = ExceptionDispatchInfo.Capture(ex);
                    Cancel();
                }
            }
        }

        internal async Task<string?> AskAsync(string sessionId, JsonElement args)
        {
            if (permission == null || _stop.IsCancellationRequested)
                return null;
            var tool = args.Field("toolCall");
            if (tool.ValueKind != JsonValueKind.Object)
                tool = args.Field("subject").Field("toolCall");
            var id = tool.Required("toolCallId");
            var prior = _tools.GetValueOrDefault(id);
            var options = args.Items("options").Select(item =>
                new AcpOption(item.Required("optionId"), item.Required("name"), item.Required("kind"))).ToArray();
            if (options.Length is 0 or > 32 || options.Select(o => o.OptionId).Distinct(StringComparer.Ordinal).Count() != options.Length)
                return null;
            var request = new AcpPermission(sessionId, id, tool.Text("title") ?? prior?.Title, tool.Text("kind") ?? prior?.Kind,
                tool.Field("rawInput") is { ValueKind: not JsonValueKind.Undefined } value ? value : prior?.Input, options);
            try
            {
                var token = _stop.Token;
                var selected = await permission(request, token).WaitAsync(token).ConfigureAwait(false);
                return !token.IsCancellationRequested && options.Any(o => o.OptionId == selected) ? selected : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        internal void ThrowIfFailed() => _failure?.Throw();

        internal void Cancel()
        {
            // A pending permission may be the last reader on this connection. Complete
            // cancellation callbacks before Dispose releases their registrations.
            try { _stop.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            Cancel();
            _stop.Dispose();
        }
    }
}
