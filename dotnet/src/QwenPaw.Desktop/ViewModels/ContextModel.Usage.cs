using QwenPaw.Core;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ContextModel
{
    private CancellationTokenSource? _counting;
    private bool _estimateUnavailable;
    public ScrollUsage? Estimate { get; private set; }
    public bool HasEstimate => Estimate != null;
    public bool HasLastInput => Estimate?.LastInputTokens != null;
    public int Budget => Shell.Provider.ContextSize;
    public double Percent => Estimate?.Percent ?? 0;
    public string Usage => Estimate != null || !HasHistory
        ? Loc.Format("ContextUsage.Tokens", Estimate?.Tokens ?? 0, Budget)
        : Loc.Get(_estimateUnavailable ? "ContextUsage.Unavailable" : "ContextUsage.Counting");
    public string Rows => Loc.Format("ContextUsage.Rows", State.EvictedRows, State.Folded.Count + State.FoldedReasoning.Count) +
        (State.DecisionLimits.Count == 0 ? "" : " · " + Loc.Format("ContextUsage.Shortened", State.DecisionLimits.Count));
    public string Breakdown => Estimate is { } value ? string.Join('\n',
        Loc.Format("ContextUsage.Messages", value.Messages),
        Loc.Format("ContextUsage.User", value.UserTokens),
        Loc.Format("ContextUsage.Assistant", value.AssistantTokens),
        Loc.Format("ContextUsage.Tools", value.ToolTokens),
        Loc.Format("ContextUsage.Archive", value.ArchiveTokens)) : "";
    public string LastInput => HasLastInput ? Loc.Format("ContextUsage.Last", Estimate!.LastInputTokens) : "";

    private void RefreshEstimate()
    {
        _counting?.Cancel();
        _counting = null;
        _estimateUnavailable = false;
        Estimate = null;
        Shell.ContextChanged();
        if (_manager != null) _ = EstimateAsync(_manager, Shell.Provider, Shell.Lifetime);
    }

    private async Task EstimateAsync(ScrollContextManager manager, ProviderProfile provider, CancellationToken lifetime)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _counting = cts;
        ScrollUsage? result = null;
        try
        {
            // Coalesce chat switches and tool frames. Counting never calls the model or mutates a chat.
            await Task.Delay(80, cts.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            result = await Task.Run(() => manager.Estimate(provider, cts.Token), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceWarning("Scroll estimate unavailable ({0}).", error.GetType().Name);
        }
        finally
        {
            if (_counting == cts)
            {
                _counting = null;
                if (!lifetime.IsCancellationRequested && _manager == manager && Shell.Provider == provider)
                {
                    Estimate = result;
                    _estimateUnavailable = result == null;
                    OnPropertyChanged(nameof(Estimate));
                    OnPropertyChanged(nameof(HasEstimate));
                    OnPropertyChanged(nameof(HasLastInput));
                    OnPropertyChanged(nameof(Percent));
                    OnPropertyChanged(nameof(Usage));
                    OnPropertyChanged(nameof(Breakdown));
                    OnPropertyChanged(nameof(LastInput));
                    Shell.ContextChanged();
                }
            }
        }
    }
}
