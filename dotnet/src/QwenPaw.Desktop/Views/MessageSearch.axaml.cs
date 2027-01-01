using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.Views;

public sealed class SearchResult(MessageHit hit)
{
    internal MessageHit Hit => hit;
    public string Title => hit.Chat.Name;
    public string Details => $"{(hit.Role == Role.User ? "You" : hit.Role.ToString())} · {hit.CreatedAt.ToLocalTime():g}";
    public string Description => $"{Title} · {Details} · {hit.Snippet}";
    public string Start => hit.Snippet[..hit.MatchStart];
    public string Term => hit.Snippet.Substring(hit.MatchStart, hit.MatchLength);
    public string End => hit.Snippet[(hit.MatchStart + hit.MatchLength)..];
}

public partial class MessageSearch : Window
{
    private readonly Stack<long> _pages = [];
    private CancellationTokenSource? _pending;
    private ShellModel _shell = null!;
    private string _agent = "";
    private ChatSpec? _chat;
    private long _before = long.MaxValue;
    private long? _next;
    private SearchResult[] _results = [];

    public MessageSearch() => InitializeComponent();

    internal MessageSearch(MainWindow owner, bool currentChat) : this()
    {
        _shell = owner.Model;
        _agent = _shell.Agent.Id;
        _chat = _shell.Chat;
        AgentName.Text = _shell.Agent.Name;
        Icon = owner.Icon;
        Width = Math.Min(Width, owner.Bounds.Width - 40);
        Height = Math.Min(Height, owner.Bounds.Height - 40);
        Scope.ItemsSource = _chat == null ? new[] { "Active chats", "Archived chats" } :
            ["Active chats", "Archived chats", "This chat"];
        Scope.SelectedIndex = currentChat && _chat != null ? 2 : _shell.ShowArchived ? 1 : 0;
        Query.Text = _shell.Search;
        Opened += (_, _) =>
        {
            Query.Focus();
            Query.SelectAll();
            Query.TextChanged += Restart;
            Scope.SelectionChanged += Restart;
            Restart(null, EventArgs.Empty);
        };
        Closed += (_, _) => _pending?.Cancel();
        Query.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _results.Length > 0)
            {
                e.Handled = true;
                Close(_results[0].Hit);
            }
        };
    }

    private void Restart(object? sender, EventArgs e)
    {
        _pages.Clear();
        _ = LoadAsync(long.MaxValue, true);
    }

    private void Back(object? sender, RoutedEventArgs e)
    {
        if (_pages.TryPop(out long cursor)) _ = LoadAsync(cursor);
    }

    private void More(object? sender, RoutedEventArgs e)
    {
        if (_next == null) return;
        _pages.Push(_before);
        _ = LoadAsync(_next.Value);
    }

    private async Task LoadAsync(long before, bool debounce = false)
    {
        _pending?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_shell.Lifetime);
        _pending = request;
        var token = request.Token;
        _before = before;
        _next = null;
        Previous.IsVisible = Next.IsVisible = false;
        Results.ItemsSource = _results = [];
        string query = Query.Text?.Trim() ?? "";
        bool selected = Scope.SelectedIndex == 2 && _chat != null;
        bool archived = selected ? _chat!.Archived : Scope.SelectedIndex == 1;
        string? chatId = selected ? _chat!.Id : null;
        try
        {
            if (query.Length == 0)
            {
                Status.Text = "Search saved messages in this agent’s local history.";
                return;
            }
            Status.Text = "Searching…";
            if (debounce) await Task.Delay(180, token);
            int large = 0;
            while (true)
            {
                var page = await _shell.Host.Store.SearchMessagesAsync(_agent, query, archived, chatId, before, 24,
                    token, EvictionIndex.VisibleText);
                token.ThrowIfCancellationRequested();
                large += page.SkippedLargeMessages;
                if (_agent != _shell.Agent.Id) { Close(); return; }
                if (page.Hits.Count == 0 && page.NextBefore is { } cursor && cursor < before)
                {
                    before = cursor;
                    continue;
                }
                _next = page.NextBefore;
                _results = page.Hits.Select(hit => new SearchResult(hit)).ToArray();
                Results.ItemsSource = _results;
                Scroller.ScrollToHome();
                Status.Text = _results.Length switch
                {
                    0 when _pages.Count > 0 => "No more matching messages.",
                    0 => "No matching messages.",
                    1 => "1 match on this page",
                    _ => $"{_results.Length} matches on this page · newest first"
                };
                if (large > 0) Status.Text += $" Skipped {large} over 64 MiB.";
                break;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Status.Text = ex.Message; }
        finally
        {
            if (_pending == request)
            {
                _pending = null;
                Previous.IsVisible = _pages.Count > 0;
                Next.IsVisible = _next != null;
            }
        }
    }

    private void OpenHit(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SearchResult result } && _results.Contains(result)) Close(result.Hit);
    }

    private void Dismiss(object? sender, RoutedEventArgs e) => Close();
}
