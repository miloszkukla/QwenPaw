using QwenPaw.Core;

namespace QwenPaw.ModelChecks;

/// <summary>One explicit, isolated diagnostic pass through a host-owned model loop.</summary>
public sealed class ModelChecker
{
    private static readonly ModelProbe[] Order = [ModelProbe.Text, ModelProbe.Tools, ModelProbe.Image, ModelProbe.Structured, ModelProbe.Video];
    private readonly IAgentLoop _loop;
    private readonly string? _agentId;
    private readonly TimeProvider _clock;

    public ModelChecker(IAgentLoop loop, string? agentId = null, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(loop);
        if (agentId != null) ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        _loop = loop;
        _agentId = agentId;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Whether the native adapter can put the diagnostic MP4 on the wire. Performs no I/O.</summary>
    public static bool CanSendVideo(ProviderProfile provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return !provider.TextOnlyTransport && ToolMedia.Supports(SyntheticProbe.VideoMime, provider.Kind);
    }

    /// <summary>
    /// Checks basic text availability before any selected optional probes. Each probe has its own deadline.
    /// No workspace, fallback, chat history or live tool runner is used.
    /// </summary>
    public async Task<ModelReport> CheckAsync(ProviderProfile provider, ModelProbe probes = ModelProbe.Text,
        int timeoutSeconds = 60, Action<ModelObservation>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider.Model);
        if (!Enum.IsDefined(provider.Kind)) throw new ArgumentOutOfRangeException(nameof(provider));
        if (probes == ModelProbe.None || (probes & ~(ModelProbe.All | ModelProbe.Video)) != 0)
            throw new ArgumentOutOfRangeException(nameof(probes));
        if (timeoutSeconds is < 1 or > 600) throw new ArgumentOutOfRangeException(nameof(timeoutSeconds));
        cancellationToken.ThrowIfCancellationRequested();

        long started = _clock.GetTimestamp();
        string fingerprint = ModelReport.Identity(provider, _agentId);
        // Keep the selected route. Omit custom sampling and stop strings from these synthetic requests.
        var profile = provider with
        {
            MaxTokens = Math.Clamp(provider.MaxTokens, 1, 256), Temperature = null, TopP = null, TopK = null,
            FrequencyPenalty = null, PresencePenalty = null, Seed = null, Stop = null
        };
        var results = new List<ModelObservation>();
        var usage = new UsageTotal();
        ModelAvailability? availability = null;
        bool stopped = false;
        foreach (var probe in Order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (probe != ModelProbe.Text && !probes.HasFlag(probe)) continue;
            if (!stopped && (probe == ModelProbe.Image && profile.TextOnlyTransport ||
                probe == ModelProbe.Video && !CanSendVideo(profile)))
            {
                var message = probe == ModelProbe.Video
                    ? "The selected adapter cannot send MP4 video. No video request was made."
                    : "The local adapter sends text only. No image request was made.";
                var unavailable = new ModelObservation(probe, CapabilityStatus.Unsupported, message, 0, null);
                results.Add(unavailable);
                progress?.Invoke(unavailable);
                continue;
            }
            var reader = new ProbeReader(_loop, SyntheticProbe.Create(profile, _agentId, probe), probe, _clock);
            var outcome = stopped ? Outcome.Skipped :
                await RunAsync(reader, probe, timeoutSeconds, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var observation = reader.Observation(outcome);
            if (probe == ModelProbe.Text)
                availability = outcome.At(_clock.GetUtcNow());
            if (observation.Usage != null)
                usage.Add(observation.Usage);
            stopped |= outcome.Stop;
            results.Add(observation);
            progress?.Invoke(observation);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new(fingerprint, _clock.GetUtcNow(), availability!, results.AsReadOnly(),
            (long)_clock.GetElapsedTime(started).TotalMilliseconds, usage.Value);
    }

    private async Task<Outcome> RunAsync(ProbeReader reader, ModelProbe probe, int timeout, CancellationToken caller)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(timeout), _clock);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, caller);
        var reading = reader.ReadAsync(lifetime.Token);
        try
        {
            var result = await reading.WaitAsync(lifetime.Token).ConfigureAwait(false);
            caller.ThrowIfCancellationRequested();
            return limit.IsCancellationRequested ? Outcome.Timeout : result;
        }
        catch (Exception ex)
        {
            if (!reading.IsCompleted)
            {
                // A custom transport may ignore cancellation. It owns only synthetic inputs and a local
                // receipt callback. Observe any late fault without delivering stale results or diagnostics.
                _ = reading.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            caller.ThrowIfCancellationRequested();
            return limit.IsCancellationRequested ? Outcome.Timeout : Outcome.Failure(probe, ex);
        }
    }
}
