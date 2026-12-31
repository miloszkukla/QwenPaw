namespace QwenPaw.Creative;

/// <summary>A validated request with a fixed destination. Only SubmitAsync resolves credentials or contacts the provider.</summary>
public sealed class CreativeOperation<T>
{
    public Uri Endpoint { get; }
    public string Model { get; }
    private Func<CancellationToken, Task<T>>? _submit;

    internal CreativeOperation(Uri endpoint, string model, Func<CancellationToken, Task<T>> submit) =>
        (Endpoint, Model, _submit) = (endpoint, model, submit);

    public Task<T> SubmitAsync(CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var action = Interlocked.Exchange(ref _submit, null) ??
            throw new InvalidOperationException("This generation request was already submitted.");
        return action(token);
    }
}
