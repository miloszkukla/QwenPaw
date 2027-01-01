using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace QwenPaw.HubClient;

internal sealed partial class MemberChat : UserControl
{
    private readonly HubChat _api;
    private readonly CancellationToken _token;
    private readonly Dictionary<string, SelectableTextBlock> _streamed = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Agent, string? Chat), string> _drafts = [];
    private string? _agent, _chatId, _runId, _before;
    private bool _busy, _sending, _stopping, _stopPending, _ownsRun, _detached, _scrollPending;
    private bool _initialized, _historyReady;
    private int _version;

    internal MemberChat(HubConnection connection, CancellationToken lifetime)
    {
        _api = new(connection);
        _token = lifetime;
        InitializeComponent();
        Composer.AddHandler(KeyDownEvent, ComposerKeyDown, RoutingStrategies.Tunnel);
        _initialized = true;
        Controls();
    }

    private bool Closed => _detached || _token.IsCancellationRequested;
    private bool Current(int version) => !Closed && version == _version;

    private void Controls()
    {
        bool ready = !Closed && !_busy && !_stopping;
        AgentList.IsEnabled = ReloadButton.IsEnabled = ready;
        HistoryList.IsEnabled = Older.IsEnabled = Latest.IsEnabled = NewButton.IsEnabled = ready && _agent != null;
        Composer.IsEnabled = ready && _agent != null && _historyReady && !Latest.IsVisible && _runId == null;
        Stop.IsVisible = _sending || _runId != null;
        Stop.IsEnabled = !_stopping && !_stopPending && !Closed && (_sending || !_busy);
        Send.IsVisible = !Stop.IsVisible;
        Send.IsEnabled = Composer.IsEnabled && !string.IsNullOrWhiteSpace(Composer.Text);
    }

    private void Status(string text, bool error = false)
    {
        if (Closed) return;
        Notice.Classes.Set("error", error);
        Notice.Text = text;
        Notice.IsVisible = text.Length > 0;
    }

    private void Remember()
    {
        if (_agent == null) return;
        var key = (_agent, _chatId);
        if (string.IsNullOrEmpty(Composer.Text)) _drafts.Remove(key);
        else
        {
            if (_drafts.Count >= 32 && !_drafts.ContainsKey(key)) _drafts.Remove(_drafts.Keys.First());
            _drafts[key] = Composer.Text;
        }
    }

    private void Reset(ChatItem? item)
    {
        _chatId = item?.Id;
        _historyReady = item == null;
        _runId = _before = null;
        _ownsRun = false;
        ChatTitle.Text = item?.Name ?? "New chat";
        Composer.Text = _agent == null ? "" : _drafts.GetValueOrDefault((_agent, _chatId), "");
        Messages.Children.Clear();
        _streamed.Clear();
        Welcome.IsVisible = item == null;
        Older.IsVisible = Latest.IsVisible = false;
        Status("");
    }

    internal Task OpenAsync() => ReadAsync(async version =>
    {
        Remember();
        var agents = await _api.AgentsAsync(_token);
        if (!Current(version)) return;
        AgentList.ItemsSource = agents;
        AgentList.SelectedItem = agents.FirstOrDefault(a => a.Id == _agent) ?? agents.FirstOrDefault();
        if (AgentList.SelectedItem is not ChatAgent selected)
        {
            _agent = null;
            HistoryList.ItemsSource = null;
            Reset(null);
            Status("No available agent. Refresh after an agent is enabled.", true);
            return;
        }
        await LoadListAsync(selected.Id, selected.Id == _agent ? _chatId : null, version);
    });

    private async Task ReadAsync(Func<int, Task> action)
    {
        if (_busy || _stopping || Closed) return;
        _busy = true;
        int version = ++_version;
        Controls();
        Status("Loading…");
        try { await action(version); }
        catch (Exception ex)
        {
            if (Current(version)) Status(ex is HubClientException ? ex.Message : "Could not load chat. Refresh to try again.", true);
        }
        finally
        {
            if (Current(version))
            {
                _busy = false;
                Controls();
            }
        }
    }

    private async Task LoadListAsync(string agent, string? current, int version)
    {
        _agent = agent;
        HistoryList.ItemsSource = null;
        Reset(null);
        Status("Loading history…");
        var history = await _api.ListAsync(agent, _token);
        if (!Current(version)) return;
        HistoryList.ItemsSource = history;
        NoHistory.IsVisible = history.Length == 0;
        var selected = history.FirstOrDefault(h => h.Id == current);
        HistoryList.SelectedItem = selected;
        if (selected == null) Status("");
        else await ShowAsync(selected, null, version);
    }

    private async Task ShowAsync(ChatItem item, string? before, int version)
    {
        if (_agent == null) return;
        Reset(item);
        Status("Loading conversation…");
        var page = await _api.HistoryAsync(_agent, item.Id, before, _token);
        if (!Current(version)) return;
        foreach (var line in page.Messages) AddLine(line.Role, line.Text);
        _before = page.Before;
        Older.IsVisible = _before != null;
        Latest.IsVisible = before != null;
        if (before == null) ScrollDown();
        else Transcript.ScrollToHome();
        var activeRun = await _api.ActiveRunAsync(_agent, item.Id, _token);
        if (!Current(version)) return;
        _runId = activeRun;
        _historyReady = true;
        Status(_runId != null ? "A reply is in progress. Stop it or refresh to see the latest messages." :
            before != null ? "Viewing earlier messages. Choose Latest to reply." :
            page.Messages.Length == 0 ? "No text messages in this page." : "");
    }

    private async void AgentChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _busy || AgentList.SelectedItem is not ChatAgent agent || agent.Id == _agent) return;
        Remember();
        await ReadAsync(version => LoadListAsync(agent.Id, null, version));
    }

    private async void HistoryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _busy || HistoryList.SelectedItem is not ChatItem item || item.Id == _chatId) return;
        Remember();
        await ReadAsync(version => ShowAsync(item, null, version));
    }

    private void NewClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || Closed) return;
        Remember();
        ++_version;
        HistoryList.SelectedItem = null;
        Reset(null);
        Controls();
        Composer.Focus();
    }

    private async void ReloadClick(object? sender, RoutedEventArgs e) => await OpenAsync();

    private async void OlderClick(object? sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not ChatItem item || _before is not { } cursor) return;
        Remember();
        await ReadAsync(version => ShowAsync(item, cursor, version));
    }

    private async void LatestClick(object? sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is ChatItem item)
            await ReadAsync(version => ShowAsync(item, null, version));
    }

    private void DraftChanged(object? sender, TextChangedEventArgs e)
    {
        if (_initialized && !Closed) Controls();
    }

    private SelectableTextBlock AddLine(string role, string text)
    {
        Welcome.IsVisible = false;
        bool user = role == "user";
        var line = new SelectableTextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Classes = { "line" } };
        string name = user ? "You" : (AgentList.SelectedItem as ChatAgent)?.Name ?? "Assistant";
        var panel = new StackPanel { Spacing = 5 };
        panel.Children.Add(new TextBlock { Text = name, Classes = { "label" }, TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(line);
        var bubble = new Border { Child = panel };
        if (user) bubble.Classes.Add("outgoing");
        // Refresh reloads the persistent history, including any turns trimmed here.
        if (Messages.Children.Count >= 100) Messages.Children.RemoveAt(0);
        Messages.Children.Add(bubble);
        return line;
    }

    private void ScrollDown()
    {
        if (_scrollPending) return;
        _scrollPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _scrollPending = false;
            if (!Closed && !Latest.IsVisible) Transcript.ScrollToEnd();
        }, DispatcherPriority.Background);
    }
}
