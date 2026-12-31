using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class ContextModel(ShellModel shell) : ObservableObject
{
    private RecallQuery? _query;
    private ScrollContextManager? _manager;
    private CancellationTokenSource? _compaction;
    private string? _cursor;
    private ScrollOptions _options = new();
    public ShellModel Shell => shell;
    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial bool Summaries { get; set; }
    [ObservableProperty] public partial decimal Trigger { get; set; }
    [ObservableProperty] public partial decimal Reserve { get; set; }
    [ObservableProperty] public partial string Search { get; set; } = "";
    [ObservableProperty] public partial string Focus { get; set; } = "";
    [ObservableProperty] public partial string? Results { get; private set; }
    [ObservableProperty] public partial string ResultLabel { get; private set; } = "";
    [ObservableProperty] public partial bool More { get; private set; }
    [ObservableProperty] public partial bool Working { get; private set; }
    [ObservableProperty] public partial ScrollState State { get; private set; } = new();
    private bool CanRecall => shell.Agent.ToolsEnabled && shell.Agent.DisabledTools?.Contains("recall_history") != true;
    public bool CanCompact => shell.Chat != null && !shell.Busy && !Working && Enabled && CanRecall;
    public string Summary => State.Summary?.Describe() ?? "No continuation summary yet.";
    public string Index => State.EvictedRows == 0 ? "No archived messages." : State.Index.Describe();
    public bool HasResults => !string.IsNullOrEmpty(Results);
    public bool HasHistory => shell.Chat != null;
    public int Budget => State.ContextSize > 0 ? State.ContextSize : shell.Provider.ContextSize;
    public double Percent => Budget == 0 ? 0 : 100d * State.InputTokens / Budget;
    public string Usage => $"{State.InputTokens:N0} / {Budget:N0} tokens";
    public string Rows => $"{State.EvictedRows:N0} archived · {State.Folded.Count:N0} folded";
    public string Status => !CanRecall
        ? "Enable tools and recall_history in Agents to use Scroll."
        : Enabled ? $"Scroll runs automatically above {Trigger:0}%." : "Automatic compaction is off.";

    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanCompact));
        OnPropertyChanged(nameof(Status));
    }

    partial void OnTriggerChanged(decimal value) => OnPropertyChanged(nameof(Status));
    partial void OnResultsChanged(string? value) => OnPropertyChanged(nameof(HasResults));
    partial void OnWorkingChanged(bool value) => OnPropertyChanged(nameof(CanCompact));

    public void Reset()
    {
        Search = Focus = "";
        Results = null;
        _query = null;
        _cursor = null;
        More = false;
    }

    public void RefreshUsage()
    {
        _manager = shell.Chat == null ? null : new ScrollContextManager(shell.Host.Store, shell.Chat);
        State = _manager?.State ?? new();
        OnPropertyChanged(string.Empty);
    }

    public void Reload()
    {
        _options = ScrollOptions.Load(shell.Host.Store, shell.Agent.Id);
        Enabled = _options.Enabled;
        Summaries = _options.GenerateSummaries;
        Trigger = (decimal)_options.TriggerRatio * 100;
        Reserve = (decimal)_options.ReserveRatio * 100;
        RefreshUsage();
    }

    [RelayCommand]
    private void Save() => shell.Guard(() =>
    {
        var next = _options with { Enabled = Enabled, GenerateSummaries = Summaries,
            TriggerRatio = (double)Trigger / 100, ReserveRatio = (double)Reserve / 100 };
        next.Save(shell.Host.Store, shell.Agent.Id);
        Reload();
        shell.Report("Scroll settings saved for " + shell.Agent.Name + ".", false);
    });

    public void Show(string value)
    {
        ResultLabel = "Command result";
        Results = value;
        More = false;
    }

    [RelayCommand]
    private void Recall(string op) => shell.Guard(() =>
    {
        if (_manager == null) return;
        var query = op switch
        {
            "next" when _query != null && _cursor != null => _query with { Cursor = _cursor },
            "sessions" => new RecallQuery("sessions"),
            "expand" => Range(),
            "tool" when !string.IsNullOrWhiteSpace(Search) => new RecallQuery("recall_tool", ToolCallId: Search.Trim()),
            "search" when !string.IsNullOrWhiteSpace(Search) => new RecallQuery("search", Query: Search.Trim()),
            _ => throw new ArgumentException("Enter words to find or a tool call ID.")
        };
        // A fresh user request can repeat a search. The model's duplicate page guard remains per turn.
        if (op != "next") RefreshUsage();
        var page = _manager!.Recall.ReadForDisplay(query, !shell.Busy, shell.Lifetime);
        _query = query;
        _cursor = page.NextCursor;
        More = _cursor != null;
        ResultLabel = query.Op switch
        {
            "sessions" => "Recent sessions",
            "expand" => $"Messages {query.Lo}–{query.Hi}",
            "recall_tool" => "Tool call and result",
            _ => "Matching turns"
        };
        Results = page.Text;
    });

    private RecallQuery Range()
    {
        var range = Search.Split([' ', '-', '–', '…', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (range.Length is < 1 or > 2 || !long.TryParse(range[0], out var lo) || !long.TryParse(range[^1], out var hi))
            throw new ArgumentException("Enter a sequence or a range such as 12–18.");
        return new("expand", lo, hi);
    }

    [RelayCommand]
    private Task CompactAsync() => shell.GuardAsync(async () =>
    {
        if (!CanCompact || shell.Chat == null) return;
        var id = shell.Chat.Id;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(shell.Lifetime);
        _compaction = cts;
        Working = true;
        try
        {
            var window = await shell.Host.Runtime.CompactAsync(id, Focus, cts.Token);
            if (shell.Chat?.Id == id)
            {
                shell.Refresh();
                shell.Report($"Scroll archived {window.Evicted:N0} messages. Full history is available in Recall.", false);
            }
        }
        finally
        {
            Working = false;
            _compaction = null;
        }
    });

    [RelayCommand] private void Cancel() => _compaction?.Cancel();
}
