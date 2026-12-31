using System.Runtime.CompilerServices;
using System.Threading.Channels;

namespace QwenPaw.RemoteAccess;

internal static class RelayEvents
{
    private const int Size = 4096;

    // Deliver the first SSE fragment immediately, then merge adjacent writes for at most 50 ms.
    internal static async IAsyncEnumerable<ReadOnlyMemory<byte>> BatchAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> body, [EnumeratorCancellation] CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queue = Channel.CreateBounded<byte[]>(1);
        var reader = queue.Reader;
        var pump = ReadAsync(body, queue.Writer, stop.Token);
        try
        {
            if (!await reader.WaitToReadAsync(ct))
                yield break;
            yield return await reader.ReadAsync(ct);
            while (await reader.WaitToReadAsync(ct))
            {
                var current = await reader.ReadAsync(ct);
                if (current.Length == Size)
                {
                    yield return current;
                    continue;
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromMilliseconds(50));
                byte[] batch = new byte[Size];
                current.CopyTo(batch, 0);
                int filled = current.Length;
                try
                {
                    while (filled < Size && await reader.WaitToReadAsync(deadline.Token))
                    {
                        if (!reader.TryPeek(out var next) || next.Length > Size - filled)
                            break;
                        current = await reader.ReadAsync(ct);
                        current.CopyTo(batch, filled);
                        filled += current.Length;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                yield return batch.AsMemory(0, filled);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await pump;
        }
    }

    private static async Task ReadAsync(IAsyncEnumerable<ReadOnlyMemory<byte>> body, ChannelWriter<byte[]> writer,
        CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in body.WithCancellation(ct))
            {
                ct.ThrowIfCancellationRequested();
                var rest = chunk;
                while (!rest.IsEmpty)
                {
                    int length = Math.Min(rest.Length, Size);
                    await writer.WriteAsync(rest[..length].ToArray(), ct);
                    rest = rest[length..];
                }
            }
            writer.TryComplete();
        }
        catch (Exception ex)
        {
            writer.TryComplete(ex);
        }
    }
}
