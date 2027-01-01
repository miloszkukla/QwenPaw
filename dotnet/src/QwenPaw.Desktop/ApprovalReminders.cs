using Avalonia.Controls;
using Avalonia.Threading;
using QwenPaw.Desktop.Views;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop;

/// <summary>Show one private reminder per pending request while the main window is in the background.</summary>
internal sealed class ApprovalReminders : IDisposable
{
    internal const string Setting = "desktop.approvalReminders";
    private readonly MainWindow _window;
    private readonly HashSet<string> _shown = new(StringComparer.Ordinal);
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private DateTimeOffset _until;
    private string? _request;
    private bool _disposed;

    internal ApprovalNotice? Notice { get; private set; }
    internal bool Enabled => _timer.IsEnabled;

    internal ApprovalReminders(MainWindow window)
    {
        _window = window;
        _timer.Tick += Tick;
        if (_window.Model.Host.Store.Setting(Setting) == "1") _timer.Start();
    }

    internal void Configure(bool enabled)
    {
        if (_disposed) return;
        _window.Model.Host.Store.SetSetting(Setting, enabled ? "1" : null);
        if (enabled) _timer.Start();
        else
        {
            _timer.Stop();
            Dismiss();
            _shown.Clear();
        }
    }

    private void Tick(object? sender, EventArgs args) => _window.Model.Guard(() => Update(DateTimeOffset.UtcNow));

    private IEnumerable<ToolApproval> Pending(DateTimeOffset now) =>
        _window.Model.Host.Runtime.Active.Select(r => r.Snapshot.Approval)
            .OfType<ToolApproval>().Where(a => a.ExpiresAt > now).OrderBy(a => a.ExpiresAt);

    internal void Update(DateTimeOffset now)
    {
        if (_disposed || !Enabled) return;
        if (_window.IsVisible && _window.WindowState != WindowState.Minimized)
        {
            Dismiss();
            if (_shown.Count > 0) _shown.IntersectWith(Pending(now).Select(a => a.Id));
            return;
        }

        var requests = Pending(now).ToArray();
        _shown.IntersectWith(requests.Select(a => a.Id));
        if (_request != null && (now >= _until || !_shown.Contains(_request))) Dismiss();
        if (Notice != null) return;
        string? id = requests.FirstOrDefault(a => !_shown.Contains(a.Id))?.Id;
        if (id == null) return;

        _shown.Add(id);
        var notice = new ApprovalNotice();
        _request = id;
        _until = now.AddSeconds(15);
        Notice = notice;
        notice.Closed += (_, _) =>
        {
            if (Notice != notice) return;
            Notice = null;
            _request = null;
        };
        notice.ReviewRequested += () =>
        {
            if (Notice != notice || _disposed || !Enabled) return;
            Dismiss();
            _window.Model.Guard(() => Review(id));
        };
        try { notice.Present(_window); }
        catch { Dismiss(); throw; }
    }

    internal void Dismiss() => Notice?.Close();

    internal void Review(string? requestId = null)
    {
        if (_disposed) return;
        var model = _window.Model;
        // Re-read the live request. A late click must never open a different approval.
        var pending = Pending(DateTimeOffset.UtcNow).FirstOrDefault(a => requestId == null || a.Id == requestId);
        if (pending != null && model.Host.Store.GetChat(pending.ChatId) is { } chat && chat.AgentId == pending.AgentId)
        {
            if (requestId != null) _window.Restore();
            if (model.Chat?.Id == chat.Id && model.Approval?.Id == pending.Id) model.Navigate("Chat");
            else model.SelectChat(chat);
        }
        else if (requestId == null)
        {
            model.Navigate("Inbox");
            model.Report(Loc.Get("Tray.NonePending"), false);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _timer.Stop();
        _timer.Tick -= Tick;
        Dismiss();
        _shown.Clear();
    }
}
