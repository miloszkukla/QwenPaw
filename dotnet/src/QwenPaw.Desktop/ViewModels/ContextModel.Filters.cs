using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ContextModel
{
    [ObservableProperty] public partial string SessionId { get; set; } = "";
    [ObservableProperty] public partial string SourceAgent { get; set; } = "";
    [ObservableProperty] public partial string FromDate { get; set; } = "";
    [ObservableProperty] public partial string ThroughDate { get; set; } = "";
    [ObservableProperty] public partial string ResultSequence { get; set; } = "";
    [ObservableProperty] public partial int KindIndex { get; set; }
    [ObservableProperty] public partial decimal Limit { get; set; } = 10;
    public bool CanChooseSource => _options.AllowCrossAgentRecall &&
        Shell.Chat is { Channel: "console", UserId: "local", Source: "chat" };

    partial void OnSearchChanged(string value) => InvalidatePage();
    partial void OnSessionIdChanged(string value) => InvalidatePage();
    partial void OnSourceAgentChanged(string value) => InvalidatePage();
    partial void OnFromDateChanged(string value) => InvalidatePage();
    partial void OnThroughDateChanged(string value) => InvalidatePage();
    partial void OnResultSequenceChanged(string value) => InvalidatePage();
    partial void OnKindIndexChanged(int value) => InvalidatePage();
    partial void OnLimitChanged(decimal value) => InvalidatePage();

    private void InvalidatePage()
    {
        _lookup?.Cancel();
        _cursor = null;
        _query = null;
        More = false;
    }

    [RelayCommand]
    private void ClearFilters()
    {
        SessionId = SourceAgent = FromDate = ThroughDate = ResultSequence = "";
        KindIndex = 0;
        Limit = 10;
    }

    private static string? Filter(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private RecallQuery Query(string op)
    {
        if (op == "next")
            return _query != null && _cursor != null ? _query with { Cursor = _cursor }
                : throw new InvalidOperationException(Loc.Get("Recall.Repeat"));
        var agent = Filter(SourceAgent);
        if (!CanChooseSource && agent != null) throw new InvalidOperationException(Loc.Get("Recall.Restricted"));
        if (Limit < 1 || Limit > 100 || decimal.Truncate(Limit) != Limit)
            throw new ArgumentException(Loc.Get("Recall.InvalidLimit"));
        string? kind = KindIndex switch { 1 => "model_turn", 2 => "tool_result", 3 => "context_msg", _ => null };
        var query = op switch
        {
            "sessions" => new RecallQuery("sessions", K: (int)Limit),
            "session" when Filter(SessionId) == null => throw new ArgumentException(Loc.Get("Recall.SupplySession")),
            "session" => new RecallQuery("session"),
            "agents" => new RecallQuery("agents", K: (int)Limit),
            "expand" => Range(),
            "tool" when Filter(Search) is { } call => new RecallQuery("recall_tool", ToolCallId: call,
                Seq: Filter(ResultSequence) is not { } raw ? null :
                    long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out long seq) && seq > 0
                        ? seq : throw new ArgumentException(Loc.Get("Recall.InvalidSequence"))),
            "search" when Filter(Search) != null || Filter(FromDate) != null || Filter(ThroughDate) != null =>
                new RecallQuery("search", Query: Filter(Search), K: (int)Limit, Kind: kind,
                    CreatedFrom: Filter(FromDate), CreatedTo: Filter(ThroughDate)),
            _ => throw new ArgumentException(Loc.Get("Recall.MissingQuery"))
        };
        return query with { SessionId = Filter(SessionId), AgentId = agent == "*" ? null : agent, AllAgents = agent == "*" };
    }
}
