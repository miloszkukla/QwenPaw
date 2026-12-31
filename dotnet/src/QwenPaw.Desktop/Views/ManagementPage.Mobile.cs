using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using QRCoder;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Mobile()
    {
        Add(Text("Mobile access", "section"),
            Text("Share one dedicated conversation through an outbound Platform connection. " +
                "Your desktop chats, agent instructions, files and tools stay private. Model usage is charged to the selected provider."));
        if (!MobileAccess.Configured)
        {
            Add(Card(Text("No mobile key configured", "label"),
                Text("Set QWENPAW_MOBILE_KEY to 32 random bytes encoded in Base64 in your secret manager. " +
                    "Keep the key outside this profile and restart QwenPaw with it in the environment."),
                Text("Sign-in opens your browser only when you choose to enroll. Mobile access also requires libsodium.")));
            return;
        }
        var mobile = Host.Mobile;
        var client = mobile.Client;
        var state = client.Status;
        var controls = Row();
        if (!state.SignedIn)
        {
            controls.Children.Add(ActionButton(state.Enrolled ? "Sign in again" : "Enroll this computer", async () =>
            {
                var name = Entry(state.Name ?? "QwenPaw desktop");
                if (!await WindowActions.DialogAsync(Owner, "Sign in to Platform",
                    Stack(Text("Open the browser to sign in and register this computer at"), Selectable(mobile.Platform.AbsoluteUri),
                        Field("Device name", name), Text("You will choose a conversation separately.")), "Open browser")) return;
                _shell.Report("Complete sign-in in your browser. Leave Connections to cancel.", false);
                await mobile.EnrollAsync(Value(name), async (uri, stop) =>
                {
                    await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        stop.ThrowIfCancellationRequested();
                        if (!await Owner.Launcher.LaunchUriAsync(uri))
                            throw new InvalidOperationException("Could not open your browser.");
                    });
                }, Token);
                await ReloadAsync("Platform sign-in complete.");
            }, "primary"));
        }
        if (state.SignedIn && !state.Enrolled && !state.RecoveryRequired)
            controls.Children.Add(ActionButton("Retry enrollment", async () =>
            {
                await client.BindAsync(Token);
                await ReloadAsync("Device enrolled.");
            }));
        if (state is { Enrolled: true, SignedIn: true })
            controls.Children.Add(ActionButton("Sign in on a phone", () => SignInPhoneAsync(mobile)));
        if (state.SignedIn)
            controls.Children.Add(ActionButton("Sign out", async () =>
            {
                if (!await _shell.Actions.ConfirmAsync("Sign out of Platform?",
                    "This keeps the independent node connection. Disconnect the node to remove access.", "Sign out")) return;
                bool done = await client.LogoutAsync(Token);
                await ReloadAsync(done ? "Signed out." : "Signed out locally. Check your Platform sessions.");
            }, "flat"));
        if (state.SignedIn || state.Enrolled || state.RecoveryRequired)
            controls.Children.Add(ActionButton("Disconnect node", async () =>
            {
                if (!await _shell.Actions.ConfirmAsync("Disconnect this computer?",
                    "Stop sharing and remove this computer’s binding. Existing phone sign-ins remain active.", "Disconnect")) return;
                bool done = await mobile.RevokeAsync(Token);
                await ReloadAsync(done ? "Disconnected." : "Local binding removed. Check Platform for remaining sessions and nodes.");
            }, "danger"));
        Add(Card(Text(state.Enrolled ? state.Name ?? "Enrolled" : "Platform", "section"),
            Text(mobile.Platform.Host + " · " + (state.SignedIn ? "Signed in" : "Signed out") + " · " +
                (state.Enrolled ? "Enrolled" : state.RecoveryRequired ? "Recovery required" : "Not enrolled")), controls));
        if (state.RecoveryRequired)
            Add(Card(Text("A previous registration or connection did not finish. Check the Platform node before enrolling again."),
                ActionButton("Retry saving binding", async () =>
                {
                    await client.RetrySaveAsync(Token);
                    await ReloadAsync("Binding saved.");
                })));
        if (!state.Enrolled) return;
        if (mobile.Shared is { } shared)
            Add(Card(Text(state.IsRunning ? "Connected" : "Connecting…", "section"),
                Text(shared.Name + " · " + shared.AgentId + " · " + shared.ProviderId + " · " + mobile.Relay.Host),
                Row(ActionButton("Stop sharing", async () =>
                {
                    await mobile.StopAsync();
                    await ReloadAsync("Sharing stopped.");
                }), ActionButton("Refresh status", () => ReloadAsync(), "flat"))));
        Add(Pair(Text("Mobile conversations", "section"), ActionButton("New mobile chat", async () =>
        {
            var name = Entry("Mobile chat");
            var provider = Select(Host.Store.Providers().Select(p => p.Id), Agent.ProviderId);
            if (!await WindowActions.DialogAsync(Owner, "New mobile chat",
                Stack(Field("Name", name), Field("Model provider", provider),
                    Text("The phone can read and write this conversation only while you share it.")), "Create")) return;
            mobile.CreateChat(_agentId, provider.SelectedItem!.ToString()!, Value(name));
            await ReloadAsync("Mobile chat created. Select Share to connect.");
        })));
        Add(ListItems(mobile.Chats(_agentId), chat =>
        {
            var actions = Row(ActionButton("View", () => _shell.SelectChat(chat), "flat"));
            if (mobile.Shared == null)
                actions.Children.Add(ActionButton("Share", async () =>
                {
                    var provider = Host.Provider(chat.ProviderId!);
                    if (!await _shell.Actions.ConfirmAsync("Share " + chat.Name + "?",
                        $"Platform can read its text and send prompts to {provider.Name} · {provider.Model}. " +
                        $"Usage applies to your provider. This connects to {mobile.Relay.Host} until you stop or exit.", "Share")) return;
                    var connection = mobile.ConnectAsync(_agentId, chat.Id, _shell.Lifetime);
                    await ReloadAsync();
                    try { await connection; }
                    finally { await ReloadAsync(); }
                }, "primary"));
            return Card(Pair(Text(chat.Name, "label"), actions), Text(chat.ProviderId + " · " + chat.UpdatedAt.LocalDateTime.ToString("g")));
        }, "Create an empty chat to share. Nothing connects automatically."));
    }

    private async Task SignInPhoneAsync(MobileAccess mobile)
    {
        if (!await _shell.Actions.ConfirmAsync("Sign in on your phone?",
            "This signs the phone in to your full Platform account, including all cloud and connected workspaces. " +
            "Scan only on a trusted phone.", "Show QR code")) return;
        bool done = await mobile.SignInPhoneAsync(async (link, stop) =>
        {
            var png = PngByteQRCodeHelper.GetQRCode(link.Url.AbsoluteUri, QRCodeGenerator.ECCLevel.M, 6);
            using var stream = new MemoryStream(png);
            using var bitmap = new Bitmap(stream);
            var image = new Image { Source = bitmap, Width = 294, Height = 294 };
            AutomationProperties.SetName(image, "Single-use phone sign-in QR code");
            var page = Stack(Text("Scan with your phone and choose Continue sign-in."), image,
                Text($"Expires at {link.ExpiresAt.LocalDateTime:T}. Cancel to invalidate this code."));
            bool scanned = await WindowActions.DialogAsync(Owner, "Scan on your phone", page, "I scanned it", token: stop);
            if (scanned) _shell.Report("Waiting for your phone. Leave Connections to cancel.", false);
            return scanned;
        }, (status, stop) => WindowActions.DialogAsync(Owner, "Check the digits",
            Stack(Text("Confirm only if the digits on your own phone match."), Text(status.VerificationCode!, "title"),
                Text("This grants access to your full Platform account.")), "Confirm this phone", token: stop), Token);
        await ReloadAsync(done ? "Phone signed in." : "Sign-in cancelled.");
    }
}
