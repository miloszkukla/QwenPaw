namespace QwenPaw.Channels;

/// <summary>One token cache per bot, with serialized acquisition and an early refresh margin.</summary>
internal sealed class ChannelToken(TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private string? _token;
    private long _issuedAt;
    private TimeSpan _lifetime;

    internal void Invalidate() => Volatile.Write(ref _token, null);

    internal async Task<string> GetAsync(Func<CancellationToken, Task<(string Token, int ExpiresInSeconds)>> acquire,
        CancellationToken cancellationToken)
    {
        await _refresh.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _token) is { } current && _clock.GetElapsedTime(_issuedAt) < _lifetime)
                return current;

            var start = _clock.GetTimestamp();
            var (token, seconds) = await acquire(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(token) || token.Any(c => c < 33 || c > 126) || seconds <= 0)
                throw new InvalidDataException("Channel returned an invalid token or lifetime.");

            _issuedAt = start;
            _lifetime = TimeSpan.FromSeconds(seconds - Math.Min(60, seconds * 0.1));
            Volatile.Write(ref _token, token);
            return token;
        }
        finally
        {
            _refresh.Release();
        }
    }
}
