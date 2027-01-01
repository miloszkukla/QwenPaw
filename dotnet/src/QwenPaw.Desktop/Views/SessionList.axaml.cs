using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using QwenPaw.Desktop.ViewModels;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.Views;

public partial class SessionList : UserControl
{
    private const int PageSize = 25;
    private ShellModel _shell = null!;
    private CancellationToken _lifetime;
    private string _agent = "";
    private SessionItem[] _rows = [];
    private CancellationTokenSource? _pending;
    private int _offset;
    private bool _archived;
    private bool _changingChannels;
    private bool _attached;

    public SessionList() => InitializeComponent();

    internal SessionList(ShellModel shell) : this()
    {
        DataContext = _shell = shell;
        _lifetime = shell.Lifetime;
        _agent = shell.Agent.Id;
        _archived = shell.ShowArchived;
        ByName.Text = shell.Search;
        Active.Content = Loc.Get("Sessions.Active");
        Archived.Content = Loc.Get("Shell.Archived");
        ByName.TextChanged += Restart;
        ByUser.TextChanged += Restart;
        Channels.SelectionChanged += Restart;
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            _ = LoadAsync(0);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            _pending?.Cancel();
        };
    }

    private bool Current => _attached && !_lifetime.IsCancellationRequested && _shell.Agent.Id == _agent;
    private Window Owner => (Window)TopLevel.GetTopLevel(this)!;

    private void Restart(object? sender, EventArgs e)
    {
        if (!_changingChannels && Current) _ = LoadAsync(0, debounce: sender is TextBox);
    }

    private void SwitchScope(object? sender, RoutedEventArgs e)
    {
        _archived = sender == Archived;
        _ = LoadAsync(0);
    }

    private void Refresh(object? sender, RoutedEventArgs e) => _ = LoadAsync(_offset);
    private void More(object? sender, RoutedEventArgs e) => _ = LoadAsync(_offset + PageSize);
    private void Back(object? sender, RoutedEventArgs e) => _ = LoadAsync(Math.Max(0, _offset - PageSize));

    private async Task LoadAsync(int offset, bool debounce = false)
    {
        if (!Current) return;
        _pending?.Cancel();
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime);
        _pending = request;
        var token = request.Token;
        var agent = _agent;
        var store = _shell.Host.Store;
        var channel = Channels.SelectedIndex > 0 ? Channels.SelectedItem as string : null;
        static string? Filter(TextBox input) => input.Text?.Trim() is { Length: > 0 } value ? value : null;
        var query = new SessionQuery(agent, _archived, Filter(ByName), Filter(ByUser), channel, offset, PageSize);
        Active.Classes.Set("active", !_archived);
        Archived.Classes.Set("active", _archived);
        Previous.IsEnabled = Next.IsEnabled = false;
        Results.ItemsSource = _rows = [];
        UpdateSelection();
        Status.Text = Loc.Get("Sessions.Loading");
        try
        {
            if (debounce) await Task.Delay(180, token);
            var page = await store.ListSessionsAsync(query, token);
            if (offset > 0 && page.Rows.Count == 0)
            {
                offset = Math.Max(0, page.Total - 1) / PageSize * PageSize;
                page = await store.ListSessionsAsync(query with { Offset = offset }, token);
            }
            token.ThrowIfCancellationRequested();
            if (!Current) return;
            _offset = offset;
            _changingChannels = true;
            try
            {
                var channels = new List<string> { Loc.Get("Sessions.AllChannels") };
                channels.AddRange(page.Channels);
                if (channel != null && !page.Channels.Contains(channel)) channels.Add(channel);
                Channels.ItemsSource = channels;
                Channels.SelectedIndex = channel == null ? 0 : channels.IndexOf(channel, 1);
            }
            finally { _changingChannels = false; }

            Active.Content = $"{Loc.Get("Sessions.Active")}  {page.ActiveCount}";
            Archived.Content = $"{Loc.Get("Shell.Archived")}  {page.ArchivedCount}";
            Results.ItemsSource = _rows = page.Rows.Select(row => new SessionItem(row, UpdateSelection)).ToArray();
            UpdateSelection();
            Scroller.ScrollToHome();
            Previous.IsEnabled = _offset > 0;
            Next.IsEnabled = _offset + _rows.Length < page.Total;
            Status.Text = page.Total == 0 ? Loc.Get("Sessions.Empty") :
                Loc.Format("Sessions.Range", _offset + 1, _offset + _rows.Length, page.Total);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested && Current) Status.Text = ex.Message; }
        finally { if (_pending == request) _pending = null; }
    }

    private void ChoosePage(object? sender, RoutedEventArgs e)
    {
        bool select = SelectPage.IsChecked == true;
        foreach (var row in _rows) row.Selected = select && !row.Running;
    }

    private void UpdateSelection()
    {
        int count = _rows.Count(item => item.Selected && !item.Running);
        int eligible = _rows.Count(item => !item.Running);
        SelectPage.IsEnabled = eligible > 0;
        SelectPage.IsChecked = count == 0 ? false : count == eligible ? true : null;
        DeleteSelection.IsEnabled = count > 0;
        DeleteSelection.Content = count == 0 ? Loc.Get("ChatActions.Delete") : $"{Loc.Get("ChatActions.Delete")} ({count})";
    }

    private SessionItem? Row(object? sender) => Current && IsEnabled &&
        sender is Button { DataContext: SessionItem item } && _rows.Contains(item) ? item : null;

    private void Open(object? sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { Snapshot.Chat: var expected }) return;
        _shell.Guard(() =>
        {
            var chat = _shell.Host.Chat(expected.Id);
            if (chat.AgentId != _agent || chat.StorageId != expected.StorageId || chat.CreatedAt != expected.CreatedAt)
                throw new InvalidOperationException("The selected conversation changed. Reload it first.");
            _shell.SelectChat(chat);
        });
    }

    private void Rename(object? sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { Running: false } row) return;
        _ = ChangeAsync(async () =>
        {
            var name = await _shell.Actions.AskAsync(Loc.Get("Navigation.RenameChat"), Loc.Get("ChatActions.ChatTitle"), row.Title);
            if (!Current || name == null || name.Trim() == row.Title || !_rows.Contains(row)) return;
            await Task.Run(() => _shell.Host.RenameSession(_agent, row.Snapshot, name.Trim()), _lifetime);
        });
    }

    private void Archive(object? sender, RoutedEventArgs e)
    {
        if (Row(sender) is not { Running: false } row) return;
        _ = ChangeAsync(() => Task.Run(() => _shell.Host.SetSessionArchivedAsync(_agent, row.Snapshot, !row.Archived),
            _lifetime));
    }

    private Task ChangeAsync(Func<Task> edit, bool refresh = true) => _shell.GuardAsync(async () =>
    {
        IsEnabled = false;
        try
        {
            await edit();
            if (refresh && !_lifetime.IsCancellationRequested && _shell.Agent.Id == _agent) _shell.Refresh();
        }
        finally
        {
            IsEnabled = true;
            if (Current) await LoadAsync(_offset);
        }
    });

    private void DeleteSelected(object? sender, RoutedEventArgs e)
    {
        if (Current && IsEnabled) Delete(_rows.Where(row => row.Selected && !row.Running).ToArray());
    }

    private void DeleteOne(object? sender, RoutedEventArgs e)
    {
        if (Row(sender) is { Running: false } row) Delete([row]);
    }

    private void Delete(SessionItem[] selected)
    {
        if (selected.Length == 0) return;
        _ = _shell.GuardAsync(async () =>
        {
            var descriptions = selected.Select(row =>
                $"{row.Title}\n{row.Details} · {row.Activity}\n{row.Snapshot.Chat.Id}");
            var body = new SelectableTextBlock
            {
                Text = Loc.Get("Sessions.Warning") + "\n\n" + string.Join("\n\n", descriptions),
                TextWrapping = TextWrapping.Wrap
            };
            if (!await WindowActions.DialogAsync(Owner, Loc.Get("Sessions.Review"), body, Loc.Get("ChatActions.Delete"),
                    token: _lifetime) || !Current || !selected.All(_rows.Contains)) return;
            var reviewed = selected.Select(item => item.Snapshot).ToArray();
            await ChangeAsync(async () =>
            {
                var token = _lifetime;
                var results = await Task.Run(() => _shell.Host.DeleteSessionsAsync(_agent, reviewed, token), token);
                if (token.IsCancellationRequested) return;
                var deleted = results.Where(row => row.Deleted).Select(row => row.ChatId).ToHashSet(StringComparer.Ordinal);
                _shell.ForgetSessions(deleted);
                if (!Current) return;
                int skipped = reviewed.Length - deleted.Count;
                int incomplete = results.Count(row => row.CleanupIncomplete);
                var message = Loc.Format("Sessions.Deleted", deleted.Count);
                if (skipped > 0) message += " · " + Loc.Format("Sessions.Skipped", skipped);
                if (incomplete > 0) message += " · " + Loc.Format("Sessions.Leftovers", incomplete);
                _shell.Report(message, skipped > 0 || incomplete > 0);
            }, refresh: false);
        });
    }
}
