using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace QwenPaw.HubClient;

internal sealed partial class MemberChat
{
    private async void ComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.KeyModifiers != KeyModifiers.None) return;
        e.Handled = true;
        await SendAsync();
    }

    private async void SendClick(object? sender, RoutedEventArgs e) => await SendAsync();

    private async Task SendAsync()
    {
        if (_busy || Closed || _stopping || _runId != null || _agent == null || !_historyReady || Latest.IsVisible ||
            string.IsNullOrWhiteSpace(Composer.Text)) return;
        string prompt = Composer.Text;
        string agent = _agent;
        var original = _chatId;
        int version = ++_version;
        _busy = _sending = true;
        _stopPending = false;
        _streamed.Clear();
        _drafts.Remove((agent, original));
        Composer.Text = "";
        AddLine("user", prompt);
        ScrollDown();
        Controls();
        Status("Sending…");

        async Task Receive(ChatPulse pulse)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!Current(version) || !_sending || agent != _agent) return;
                if (_runId == null)
                {
                    _runId = pulse.RunId;
                    _ownsRun = true;
                    if (_chatId == null)
                    {
                        _chatId = pulse.ChatId;
                        string title = string.Join(' ', prompt.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
                        if (title.Length > 80) title = title[..(char.IsHighSurrogate(title[79]) ? 79 : 80)] + "…";
                        ChatTitle.Text = title;
                        var item = new ChatItem(pulse.ChatId, title);
                        ChatItem[] previous = HistoryList.ItemsSource as ChatItem[] ?? [];
                        HistoryList.ItemsSource = (ChatItem[])[item, .. previous];
                        HistoryList.SelectedItem = item;
                        NoHistory.IsVisible = false;
                    }
                    Status("Waiting for a reply…");
                    if (_stopPending) _ = StopAsync();
                }
                if (_runId != pulse.RunId || _chatId != pulse.ChatId || pulse.Message is not { } message) return;
                if (_streamed.TryGetValue(message.Id, out var line)) line.Text = message.Text;
                else
                {
                    if (_streamed.Count >= 100) throw new HubClientException("Open history to view the remaining messages.");
                    _streamed.Add(message.Id, AddLine(message.Role, message.Text));
                }
                if (!_stopping) Status("Receiving reply…");
                ScrollDown();
            });
        }

        try
        {
            string result = await _api.SendAsync(agent, original, prompt, Receive, _token);
            if (!Current(version)) return;
            if (result != "waiting_for_approval")
            {
                _runId = null;
                _ownsRun = false;
            }
            Status(result switch
            {
                "completed" => "",
                "cancelled" => "Generation stopped.",
                "waiting_for_approval" => "This run needs approval. You can stop it here.",
                _ => "The reply did not complete. Refresh to check history."
            }, result is not ("completed" or "cancelled"));
        }
        catch (Exception ex)
        {
            if (!Current(version)) return;
            string detail = ex is HubClientException ? ex.Message : "The connection was interrupted.";
            Status(detail + " Check history before sending again.", true);
            // Without response headers the POST outcome is unknown. Never resubmit or guess which run to cancel.
            if (_runId == null) Composer.Text = prompt;
        }
        finally
        {
            if (Current(version))
            {
                _busy = _sending = _stopPending = false;
                Controls();
                if (Composer.IsEnabled && IsEffectivelyVisible) Composer.Focus();
            }
        }
    }

    private async void StopClick(object? sender, RoutedEventArgs e)
    {
        if (_sending && _runId == null)
        {
            _stopPending = true;
            Status("Waiting for the run ID to stop this reply…");
            Controls();
            return;
        }
        await StopAsync();
    }

    private async Task StopAsync()
    {
        if (Closed || _stopping || _agent == null || _runId is not { } id) return;
        int version = _version;
        _stopping = true;
        _stopPending = false;
        Status("Stopping generation…");
        Controls();
        try
        {
            bool stopped = await _api.StopAsync(_agent, id, _token);
            if (!Current(version) || _runId != id) return;
            if (!_sending)
            {
                _runId = null;
                _ownsRun = false;
            }
            Status(stopped ? "Stop requested." : "This run is no longer active. Refresh to check history.");
        }
        catch (Exception)
        {
            if (Current(version) && _runId == id)
                Status("Could not confirm the stop. Refresh to check the run.", true);
        }
        finally
        {
            _stopping = false;
            if (!Closed) Controls();
        }
    }

    internal Task DetachAsync(CancellationToken ct)
    {
        _detached = true;
        ++_version;
        Composer.Text = "";
        Messages.Children.Clear();
        _streamed.Clear();
        _drafts.Clear();
        HistoryList.ItemsSource = AgentList.ItemsSource = null;
        ChatTitle.Text = Notice.Text = "";
        return _ownsRun && !_stopping && _runId is { } run && _agent is { } agent
            ? _api.StopAsync(agent, run, ct) : Task.CompletedTask;
    }
}
