using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;

namespace QwenPaw.HubClient;

internal sealed partial class TeamPane : UserControl, IDisposable
{
    private readonly HubConnection _connection;
    private readonly bool _invitations;
    private readonly CancellationTokenSource _stop;
    private readonly CancellationToken _token;
    private readonly Button _refresh;
    private readonly TextBlock _notice = Text("", "muted");
    private readonly StackPanel _body = new() { Spacing = 16 };
    private readonly ContentControl _reveal = new() { IsVisible = false };
    private TextBox? _codes;
    private bool _busy;
    private bool _disposed;

    internal TeamPane(HubConnection connection, bool invitations, CancellationToken lifetime)
    {
        _connection = connection;
        _invitations = invitations;
        _stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
        _token = _stop.Token;
        _token.Register(() =>
        {
            if (Dispatcher.UIThread.CheckAccess()) ClearCodes();
            else Dispatcher.UIThread.Post(ClearCodes);
        });

        _refresh = ButtonFor("Refresh", "team.refresh");
        _refresh.Click += async (_, _) => await RefreshAsync();
        Grid.SetColumn(_refresh, 1);
        var heading = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Children = { Text(invitations ? "Invitations" : "Account", "title"), _refresh }
        };
        AutomationProperties.SetLiveSetting(_notice, AutomationLiveSetting.Polite);
        AutomationProperties.SetAutomationId(_notice, "team.notice");
        _notice.IsVisible = false;
        Content = new ScrollViewer
        {
            Content = new StackPanel
            {
                MaxWidth = 1000, Margin = new Thickness(24), Spacing = 16,
                Children = { heading, _notice, _reveal, _body }
            }
        };
    }

    internal Task RefreshAsync() => RunAsync("Loading…", async () =>
    {
        ClearCodes();
        if (_invitations)
        {
            if (!_connection.Identity.IsAdmin)
            {
                Notice("Only administrators can manage invitations.", true);
                return;
            }
            await LoadInvitationsAsync();
        }
        else await LoadAccountAsync();
    });

    private async Task RunAsync(string pending, Func<Task> action)
    {
        if (_busy || _token.IsCancellationRequested) return;
        _busy = true;
        _body.IsEnabled = _refresh.IsEnabled = false;
        Notice(pending);
        try
        {
            await action();
            if (!_token.IsCancellationRequested && _notice.Text == pending) Notice("");
        }
        catch (OperationCanceledException) when (_token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_token.IsCancellationRequested)
                Notice(ex is HubClientException ? ex.Message : "Could not complete the request. Refresh to check the latest state.", true);
        }
        finally
        {
            _busy = false;
            if (!_token.IsCancellationRequested) _body.IsEnabled = _refresh.IsEnabled = true;
        }
    }

    private void Notice(string message, bool error = false)
    {
        _notice.Classes.Set("error", error);
        _notice.Classes.Set("muted", !error);
        _notice.Text = message;
        _notice.IsVisible = message.Length > 0;
    }

    private static TextBlock Text(string text, string? style = null)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        if (style != null) label.Classes.Add(style);
        return label;
    }

    private static Border Card(params Control[] content)
    {
        var stack = new StackPanel { Spacing = 12 };
        stack.Children.AddRange(content);
        return new Border { Classes = { "card" }, Child = stack };
    }

    private static WrapPanel Row(params Control[] controls)
    {
        var row = new WrapPanel { ItemSpacing = 12, LineSpacing = 8 };
        row.Children.AddRange(controls);
        return row;
    }

    private static T Named<T>(T control, string label, string id) where T : Control
    {
        AutomationProperties.SetName(control, label);
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private static Button ButtonFor(string label, string id, string? style = null)
    {
        var button = Named(new Button { Content = label }, label, id);
        if (style != null) button.Classes.Add(style);
        return button;
    }

    private bool Current(Control control) =>
        !_busy && !_token.IsCancellationRequested && control.IsEffectivelyEnabled && control.GetLogicalAncestors().Contains(this);

    private void Confirm(ContentControl slot, Button source, string question, string label, Func<Task> action)
    {
        if (!Current(source)) return;
        var cancel = ButtonFor("Cancel", "team.cancel");
        var confirm = ButtonFor(label, "team.confirm", "danger");
        var previous = slot.Content;
        cancel.Click += (_, _) =>
        {
            if (!Current(cancel)) return;
            slot.Content = previous;
            source.Focus();
        };
        confirm.Click += async (_, _) =>
        {
            if (!Current(confirm)) return;
            slot.Content = previous;
            await action();
        };
        AutomationProperties.SetHelpText(confirm, question);
        slot.Content = new StackPanel { Spacing = 8, Children = { Text(question), Row(cancel, confirm) } };
        cancel.Focus();
    }

    private static bool ValidId(string? value) => value is { Length: 32 } && value.All(char.IsAsciiHexDigit);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Cancel();
        _stop.Dispose();
        ClearCodes();
        _body.Children.Clear();
    }
}
