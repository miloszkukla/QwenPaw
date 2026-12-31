using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Acp;

public sealed partial class AcpDelegation
{
    private sealed record PendingPermission(string Id, string CallId, string? Title, string? Kind, JsonElement? Input,
        AcpOption[] Options)
    {
        internal readonly TaskCompletionSource<string?> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal object Summary => new
        {
            permission_id = Id,
            title = Title,
            kind = Kind,
            options = Options.Select(o => new { option_id = o.OptionId, name = o.Name, kind = o.Kind })
        };

        internal string Describe(string runner, AcpOption choice) => JsonSerializer.Serialize(new
        {
            runner,
            permission_id = Id,
            tool_call_id = CallId,
            title = Title,
            kind = Kind,
            input = Input,
            selected = new { option_id = choice.OptionId, name = choice.Name, kind = choice.Kind }
        }, Display);
    }

    private Task<string?> AskAsync(Conversation session, Turn turn, AcpPermission request, CancellationToken token)
    {
        // Never offer persistent grants. Omit the external tool input from the model's transcript.
        var options = request.Options.Where(o => o.Kind is "allow_once" or "reject_once").ToArray();
        if (options.Length is 0 or > 16 || request.Title?.Length > 512 || request.Kind?.Length > 128 ||
            request.ToolCallId.Length > 256 || request.RawInput?.GetRawText().Length > 4096 ||
            options.Any(o => o.Name.Length > 256 || o.OptionId.Length > 128 || string.IsNullOrWhiteSpace(o.OptionId)))
            return Task.FromResult<string?>(null);
        var permission = new PendingPermission(Guid.NewGuid().ToString("N"), request.ToolCallId, request.Title,
            request.Kind, request.RawInput, options);
        if (session.Secrets.Length != 0 && (session.ContainsSecret(request.ToolCallId) || session.ContainsSecret(request.Title ?? "") ||
            session.ContainsSecret(request.Kind ?? "") || request.RawInput != null && ContainsSecret(session, request.RawInput.Value) ||
            options.Any(o => session.ContainsSecret(o.Name) || session.ContainsSecret(o.OptionId))))
            return Task.FromResult<string?>(null);

        lock (_gate)
        {
            if (token.IsCancellationRequested || !ReferenceEquals(turn, session.Turn) || turn.Stop.IsCancellationRequested ||
                session.Closing != null || turn.Pending != null || request.SessionId != session.SessionId)
                return Task.FromResult<string?>(null);
            turn.Pending = permission;
            session.State = "permission_required";
            session.Updated = DateTimeOffset.UtcNow;
            turn.Next.TrySetResult(Snapshot(session, session.Runner.Name));
            return permission.Decision.Task.WaitAsync(token);
        }
    }

    private static bool ContainsSecret(Conversation session, JsonElement item) => item.ValueKind switch
    {
        JsonValueKind.Array => item.EnumerateArray().Any(i => ContainsSecret(session, i)),
        JsonValueKind.Object => item.EnumerateObject().Any(p =>
            session.ContainsSecret(p.Name) || ContainsSecret(session, p.Value)),
        _ => session.ContainsSecret(item.ToString())
    };

    private static ToolReview ReviewPermission(Conversation session, Command command)
    {
        if (session.Turn?.Pending is not { } pending || session.Turn.Stop.IsCancellationRequested ||
            pending.Id != command.PermissionId ||
            pending.Options.SingleOrDefault(o => o.OptionId == command.Message) is not { } selected)
            return new(true, "Check status and supply the current permission_id and an exact one-time option ID.");
        var title = selected.Kind == "allow_once" ? "Allow this external action once?" : "Reject this external action once?";
        return new(Message: title + "\nThe external runner supplied these details.\n" +
            pending.Describe(session.Runner.Name, selected));
    }

    private static Turn RespondLocked(Conversation session, Command command)
    {
        var turn = session.Turn!;
        var permission = turn.Pending!;
        turn.Pending = null;
        turn.Next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        session.State = "running";
        session.Updated = DateTimeOffset.UtcNow;
        permission.Decision.TrySetResult(command.Message);
        return turn;
    }
}