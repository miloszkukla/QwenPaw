namespace QwenPaw.Mcp.Tests;

internal sealed class CatalogPolicy : IMcpAuthorizer
{
    internal List<McpTrustRequest> Requests { get; } = [];
    internal McpOperation? Deny { get; set; }
    internal McpOperation? Pause { get; set; }
    internal TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal TaskCompletionSource<bool> Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<bool> AuthorizeAsync(McpTrustRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        if (request.Operation == Pause)
        {
            Paused.TrySetResult();
            return new(Continue.Task);
        }
        return ValueTask.FromResult(request.Operation != Deny);
    }
}
