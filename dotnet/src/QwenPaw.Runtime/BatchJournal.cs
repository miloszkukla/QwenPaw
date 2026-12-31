using QwenPaw.Batch;
using QwenPaw.Core;

namespace QwenPaw.Runtime;

// The provider requested one call. Keep a single result slot, even when the process stops between two steps.
// The caller already owns the per-run execution gate. Child calls must use its inner policy dispatcher.
internal sealed class BatchJournal(IPawStore store, string chatId, string runId, Func<ToolCall, Task<ChatMessage>> dispatch)
{
    private ChatMessage? _receipt;
    private bool _recall;
    private int _finished;
    private int _errors;

    internal Task<ChatMessage> ExecuteAsync(ToolCall call, CancellationToken token)
    {
        _receipt = new(Role.Tool, "", ToolCallId: call.Id, ToolName: call.Name, IsError: true, IsPartial: true);
        return ToolBatch.ExecuteAsync(call, ChildAsync, token);
    }

    private async Task<ChatMessage> ChildAsync(ToolCall child, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _recall |= child.Name is "recall_history" or "recall_history_sql" or "recall_history_python" or "recall_context";
        void Save(string detail) => store.Append(chatId, _receipt! with
        {
            Text = $"Incomplete batch · {_finished} {(_finished == 1 ? "action" : "actions")} returned · " +
                $"{_errors} failed. {detail} Verify before retrying."
        }, runId);
        Save($"Requested {child.Name}. Its outcome may be unknown.");
        var result = await dispatch(child).ConfigureAwait(false);
        _finished++;
        if (result.IsError) _errors++;
        Save($"Last action · {child.Name}.");
        return result;
    }

    internal ChatMessage Finish(ChatMessage result) => _receipt == null ? result : result with
    {
        Id = _receipt.Id, CreatedAt = _receipt.CreatedAt, ContextTag = _recall ? "batch_recall" : null
    };
}
