using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace QwenPaw.HubClient;

/// <summary>A standalone trusted-local client. Each window owns its credentials, navigation and chat state.</summary>
public sealed partial class HubWindow : Window
{
    private readonly Func<HttpMessageHandler>? _fixture;
    private readonly CancellationTokenSource _window = new();
    private readonly DispatcherTimer _expiration = new() { Interval = TimeSpan.FromSeconds(15) };
    private CancellationTokenSource? _session;
    private HubConnection? _connection;
    private TeamPane? _team;
    private MemberChat? _chat;
    private bool _register;
    private bool _closed;
    private bool _authenticating;

    public HubWindow() : this(8000) { }

    public HubWindow(int port) : this(port, null) { }

    internal HubWindow(int port, Func<HttpMessageHandler>? fixture)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, 65535);
        _fixture = fixture;
        InitializeComponent();
        PortBox.Text = port.ToString(CultureInfo.InvariantCulture);
        Opened += (_, _) => UsernameBox.Focus();
        Closed += async (_, _) =>
        {
            _closed = true;
            _window.Cancel();
            await EndSessionAsync(false);
            _window.Dispose();
        };
        _expiration.Tick += (_, _) =>
        {
            if (_connection == null) return;
            try
            {
                if (DateTimeOffset.UtcNow < _connection.Identity.ExpiresAt) return;
            }
            catch (HubClientException) { }
            _ = EndSessionAsync(true);
        };
    }

    private void ClearSecrets()
    {
        PasswordBox.Text = ConfirmBox.Text = CodeBox.Text = "";
    }

    private void SetMode(bool register)
    {
        ClearSecrets();
        _register = register;
        Introduction.Text = register ? "Create your account with an invitation." : "Sign in to your local team account.";
        InvitationFields.IsVisible = register;
        Authenticate.Content = register ? "Create account" : "Sign in";
        SwitchMode.Content = register ? "Back to sign in" : "Join with an invitation";
        Notice("");
    }

    private void SwitchClick(object? sender, RoutedEventArgs e)
    {
        if (_authenticating || _connection != null) return;
        SetMode(!_register);
        UsernameBox.Focus();
    }

    private void Notice(string text, bool error = false)
    {
        SignInNotice.Classes.Set("error", error);
        SignInNotice.Classes.Set("muted", !error);
        SignInNotice.Text = text;
        SignInNotice.IsVisible = text.Length > 0;
    }

    private async void AuthenticateClick(object? sender, RoutedEventArgs e)
    {
        if (_authenticating || _connection != null || _closed || !SignInView.IsEnabled) return;
        string username = UsernameBox.Text?.Trim() ?? "";
        string password = PasswordBox.Text ?? "";
        string port = PortBox.Text ?? "";
        string code = CodeBox.Text?.Trim() ?? "";
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out int number) ||
            number is < 1 or > 65535 || port[0] == '0')
        {
            Notice("Enter a port from 1 to 65535.", true);
            PortBox.Focus();
            return;
        }
        if (username.Length == 0 || password.Length == 0)
        {
            Notice("Enter your username and password.", true);
            (username.Length == 0 ? UsernameBox : PasswordBox).Focus();
            return;
        }
        if (_register && (password.Length < 8 || password != ConfirmBox.Text || code.Length == 0))
        {
            Notice(password.Length < 8 ? "Use a password of at least eight characters." :
                password != ConfirmBox.Text ? "The passwords differ." : "Enter your invitation code.", true);
            (password.Length < 8 ? PasswordBox : password != ConfirmBox.Text ? ConfirmBox : CodeBox).Focus();
            return;
        }

        _authenticating = true;
        SignInView.IsEnabled = false;
        ClearSecrets();
        Notice(_register ? "Creating account…" : "Signing in…");
        HubConnection? pending = null;
        try
        {
            pending = new HubConnection("http://127.0.0.1:" + port, _fixture?.Invoke());
            if (_register)
            {
                await pending.RegisterAsync(username, password, code, _window.Token);
                if (_closed) return;
                SetMode(false);
                Notice("Account created. Enter your password to sign in.");
                return;
            }
            await pending.LoginAsync(username, password, _window.Token);
            if (_closed) return;
            var identity = pending.Identity;
            _session = new();
            _connection = pending;
            var current = pending;
            pending = null;
            current.Expired += () => Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_connection, current)) _ = EndSessionAsync(true);
            });
            MemberName.Text = identity.Username;
            MemberRole.Text = identity.IsAdmin ? "Administrator" : "Member";
            UsernameBox.Text = "";
            Authenticate.IsDefault = false;
            InviteTab.IsVisible = identity.IsAdmin;
            SignInView.IsVisible = false;
            MemberView.IsVisible = true;
            _expiration.Start();
            AccountTab.Focus();
            _ = NavigateAsync(AccountTab);
        }
        catch (Exception ex)
        {
            if (!_closed && _connection == null)
                Notice(ex is HubClientException ? ex.Message : "Could not connect. Check the local Hub and port.", true);
        }
        finally
        {
            pending?.Dispose();
            _authenticating = false;
            if (!_closed && _connection == null)
            {
                SignInView.IsEnabled = true;
                PasswordBox.Focus();
            }
        }
    }

    private async void NavigateClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button tab) await NavigateAsync(tab);
    }

    private async Task NavigateAsync(Button tab)
    {
        if (_connection is not { } connection || _session is not { } session || _closed) return;
        if (tab == InviteTab && !InviteTab.IsVisible) return;
        if (Page.Content != null && tab.Classes.Contains("active")) return;
        foreach (var button in new[] { AccountTab, ChatTab, InviteTab })
        {
            button.Classes.Set("active", button == tab);
            AutomationProperties.SetItemStatus(button, button == tab ? "Selected" : "");
        }
        _team?.Dispose();
        _team = null;
        try
        {
            if (tab == ChatTab)
            {
                _chat ??= new MemberChat(connection, session.Token);
                Page.Content = _chat;
                await _chat.OpenAsync();
            }
            else
            {
                _team = new TeamPane(connection, tab == InviteTab, session.Token);
                Page.Content = _team;
                await _team.RefreshAsync();
            }
        }
        catch (Exception)
        {
            if (ReferenceEquals(connection, _connection) && tab.Classes.Contains("active"))
                Page.Content = new TextBlock { Text = "Could not open this page. Try again.", Classes = { "error" } };
        }
    }

    private async void SignOutClick(object? sender, RoutedEventArgs e) => await EndSessionAsync(false);

    private async Task EndSessionAsync(bool expired)
    {
        _expiration.Stop();
        var connection = _connection;
        _connection = null;
        var session = _session;
        _session = null;
        var chat = _chat;
        _chat = null;
        _team?.Dispose();
        _team = null;
        Page.Content = null;
        MemberView.IsVisible = false;
        MemberName.Text = MemberRole.Text = UsernameBox.Text = "";
        InviteTab.IsVisible = false;
        SetMode(false);
        SignInView.IsVisible = true;
        SignInView.IsEnabled = false;
        if (connection == null) return;
        Notice("Signing out…");
        bool revoked = false;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            using var stopLimit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var stop = chat?.DetachAsync(stopLimit.Token) ?? Task.CompletedTask;
            session?.Cancel();
            try { await stop; }
            catch (Exception) { /* Stop is best-effort. Still attempt to revoke the session. */ }
            if (!expired)
            {
                await connection.LogoutAsync(limit.Token);
                revoked = true;
            }
        }
        catch (Exception) { /* The local session is discarded even when the Hub cannot be reached. */ }
        finally
        {
            connection.Dispose();
            session?.Dispose();
        }
        if (_closed) return;
        Authenticate.IsDefault = true;
        SignInView.IsEnabled = true;
        Notice(expired ? "This session expired or was revoked. Sign in again." :
            revoked ? "Signed out." : "Signed out here. The Hub could not confirm revocation.", !revoked);
        UsernameBox.Focus();
    }
}
