using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace QwenPaw.HubClient.Tests;

public sealed partial class WindowTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static T Find<T>(Control parent, string name) where T : Control =>
        parent.FindControl<T>(name) ?? throw new InvalidOperationException(name);

    private static void Click(Control parent, string name)
    {
        var button = Find<Button>(parent, name);
        Assert.True(button.IsEffectivelyEnabled && button.IsEffectivelyVisible, name);
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private static async Task Until(Func<bool> ready)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (!ready()) await Task.Delay(20, limit.Token);
    }

    private static async Task Draw(HubWindow window, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(window.UpdateLayout, DispatcherPriority.Background);
        using var bitmap = window.CaptureRenderedFrame();
        Assert.NotNull(bitmap);
        if (Environment.GetEnvironmentVariable("QWENPAW_TEST_HUB_FRAMES") == "1")
            bitmap.Save(Path.Combine(AppContext.BaseDirectory, $"fixture-{name}.png"),
                new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
    }

    private static void Enter(HubWindow window, string user)
    {
        Find<TextBox>(window, "UsernameBox").Text = user;
        Find<TextBox>(window, "PasswordBox").Text = ControlFixture.Passphrase;
        Click(window, "Authenticate");
    }

    [AvaloniaTheory]
    [InlineData(700, 540, false)]
    [InlineData(1000, 720, true)]
    [InlineData(1280, 820, false)]
    public async Task LoginFitsTheWindowAndAcceptsOnlyAnExplicitLocalPort(int width, int height, bool dark)
    {
        int clients = 0;
        var window = new HubWindow(8012, () => { clients++; throw new InvalidOperationException(); })
        {
            Width = width, Height = height, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light
        };
        window.Show();
        try
        {
            await Draw(window, "login-" + width);
            var user = Find<TextBox>(window, "UsernameBox");
            var password = Find<TextBox>(window, "PasswordBox");
            var port = Find<TextBox>(window, "PortBox");
            Assert.Equal("8012", port.Text);
            Assert.Equal("Username", AutomationProperties.GetName(user));
            Assert.True(user.Bounds.Width >= 300);
            Assert.True(user.IsFocused);
            window.KeyTextInput("member");
            window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Tab, RawInputModifiers.None);
            Assert.True(password.IsFocused);
            Assert.NotEqual('\0', password.PasswordChar);
            Assert.False(password.IsUndoEnabled);
            port.Text = "65536";
            window.KeyTextInput("invalid input");
            Click(window, "Authenticate");
            Assert.Equal(0, clients);
            Assert.True(port.IsFocused);
            Assert.Contains("65535", Find<TextBlock>(window, "SignInNotice").Text);
            Click(window, "SwitchMode");
            Assert.True(string.IsNullOrEmpty(password.Text));
            Assert.True(Find<TextBox>(window, "CodeBox").IsEffectivelyVisible);
            await Draw(window, "register-" + width);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public async Task AdminSelectionAndTwoOpenWindowsKeepMemberChatsSeparate()
    {
        await using var hub = new ControlFixture();
        var member = hub.Hub.Accounts.CreateUser("member", ControlFixture.Passphrase);
        await using var personal = new MemberApi("personal answer");
        await using var team = new MemberApi("admin answer");
        HttpMessageHandler Connect() => hub.Client(user => user.UserId == member.UserId ? personal : team);
        var owner = new HubWindow(8000, Connect);
        var colleague = new HubWindow(8000, Connect);
        owner.Show();
        colleague.Show();
        try
        {
            Enter(colleague, "member");
            await Until(() => Find<Button>(colleague, "ChatTab").IsEffectivelyVisible);
            Click(colleague, "ChatTab");
            var chat = Assert.IsType<MemberChat>(Find<ContentControl>(colleague, "Page").Content);
            await Until(() => Find<TextBox>(chat, "Composer").IsEnabled);
            Find<TextBox>(chat, "Composer").Text = "Private message";
            await Until(() => Find<Button>(chat, "Send").IsEnabled);
            Click(chat, "Send");
            await Until(() => HasLine(chat, "personal answer") && !Find<Button>(chat, "Stop").IsVisible);

            Enter(owner, "owner");
            ComboBox? Picker() => owner.GetVisualDescendants().OfType<ComboBox>()
                .SingleOrDefault(x => AutomationProperties.GetAutomationId(x) == "team.member");
            await Until(() => Picker() != null);
            var picker = Picker()!;
            picker.SelectedItem = picker.Items.Single(item => item?.ToString() == "member");
            await Until(() => owner.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "member · Token usage"));
            Click(owner, "ChatTab");
            var own = Assert.IsType<MemberChat>(Find<ContentControl>(owner, "Page").Content);
            await Until(() => Find<TextBox>(own, "Composer").IsEnabled);
            Assert.True(Find<TextBlock>(own, "NoHistory").IsVisible);
            Assert.Empty(Find<ListBox>(own, "HistoryList").Items);
            Assert.False(HasLine(own, "Private message"));
            Assert.True(HasLine(chat, "personal answer"));
        }
        finally
        {
            owner.Close();
            colleague.Close();
        }
    }

    [AvaloniaFact]
    public async Task InvitedUserMustSignInAndRevocationClearsTheWindow()
    {
        await using var test = new ControlFixture();
        var invite = test.Hub.Accounts.CreateInvitations(1, TimeSpan.FromHours(1)).Single();
        var window = new HubWindow(8000, test.Client);
        window.Show();
        try
        {
            Click(window, "SwitchMode");
            Find<TextBox>(window, "ConfirmBox").Text = ControlFixture.Passphrase;
            Find<TextBox>(window, "CodeBox").Text = invite.Code;
            Enter(window, "tester");
            await Until(() => Find<Button>(window, "Authenticate").IsEffectivelyEnabled);
            Assert.Contains("Account created", Find<TextBlock>(window, "SignInNotice").Text);
            foreach (var box in new[] { "PasswordBox", "ConfirmBox", "CodeBox" })
                Assert.True(string.IsNullOrEmpty(Find<TextBox>(window, box).Text));
            Assert.False(Find<Grid>(window, "MemberView").IsVisible);
            Find<TextBox>(window, "PasswordBox").Focus();
            window.KeyTextInput(ControlFixture.Passphrase);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Until(() => window.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "tester · Token usage"));
            Assert.False(Find<Button>(window, "InviteTab").IsVisible);
            Assert.Equal("tester", Find<TextBlock>(window, "MemberName").Text);
            await Draw(window, "member");
            var member = test.Hub.Accounts.ListUsers().Single(u => !u.IsAdmin);
            test.Hub.Accounts.RevokeSessions(member.UserId);
            var refresh = window.GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetAutomationId(b) == "team.refresh");
            refresh.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Until(() => Find<ScrollViewer>(window, "SignInView").IsEffectivelyEnabled);
            Assert.Contains("revoked", Find<TextBlock>(window, "SignInNotice").Text);
            Assert.Empty(Find<TextBlock>(window, "MemberName").Text!);
            Assert.Null(Find<ContentControl>(window, "Page").Content);
            Enter(window, "owner");
            await Until(() => Find<Button>(window, "InviteTab").IsEffectivelyVisible);
            Click(window, "InviteTab");
            await Until(() => window.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Invitations"));
            await Draw(window, "invitations");
        }
        finally { window.Close(); }
    }
}
