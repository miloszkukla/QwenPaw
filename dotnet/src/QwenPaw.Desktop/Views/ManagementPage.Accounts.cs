using Avalonia.Controls;
using Avalonia.Threading;
using QwenPaw.Authorization;
using QwenPaw.Host;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void AddLoginActions(Panel actions, string source, Connector? connector)
    {
        var accounts = Host.Accounts;
        bool mcp = connector != null;
        var current = accounts.Selected(_agentId, source, mcp);
        if (current != null)
        {
            actions.Children.Add(ActionButton("Check login", async () =>
            {
                var status = await accounts.StatusAsync(_agentId, source, mcp, Token);
                var detail = status.Authorized ? "Signed in" : status.CanRefresh ? "Refresh available" : "Sign-in required";
                _shell.Report(detail + (status.ExpiresAt is { } at ? $" · Expires {at.LocalDateTime:g}" : ""), false);
            }));
            actions.Children.Add(ActionButton("Sign out", async () =>
            {
                await accounts.SignOutAsync(_agentId, source, mcp, Token);
                await ReloadAsync("Local login removed. The provider may also offer account revocation.");
            }, "flat"));
        }
        if (current?.Key.Purpose == OAuthPurpose.Provider) return;
        actions.Children.Add(ActionButton("Sign in", async () =>
        {
            var client = Entry(current?.ClientId, "Public client ID");
            var issuer = Entry(current?.TrustedIssuer?.AbsoluteUri, "https://issuer.example.org");
            var scope = Entry(current?.Scope, "Optional scopes");
            var register = Toggle("Register a public client with this server", current?.AllowDynamicRegistration == true);
            var form = Stack(Text("Open the browser to sign in as " + Agent.Name + " at"),
                Selectable(connector?.Endpoint ?? "https://openrouter.ai"),
                Text(accounts.Persistent ? "The login will be encrypted in this profile." :
                    "This login stays in memory until the app exits."));
            if (mcp)
            {
                form.Children.Add(Field("Client ID", client));
                form.Children.Add(register);
                form.Children.Add(Field("Trusted issuer for a separate sign-in server", issuer));
                form.Children.Add(Field("Scope", scope));
            }
            if (!await WindowActions.DialogAsync(Owner, "Sign in to " + source, form, "Open browser")) return;
            if (mcp && (register.IsChecked == true) == (Optional(client) != null))
                throw new ArgumentException("Enter a client ID or choose registration.");
            var options = connector == null ? OAuthOptions.OpenRouter(_agentId, source) :
                OAuthOptions.Mcp(_agentId, source, new(connector.Endpoint), Optional(client), Optional(scope),
                    Optional(issuer) is { } url ? new Uri(url) : null, register.IsChecked == true);
            _shell.Report("Waiting for sign-in. Leave this page to cancel.", false);
            await accounts.SignInAsync(_agentId, source, options, async (uri, stop) =>
            {
                await Dispatcher.UIThread.InvokeAsync(async () =>
                {
                    stop.ThrowIfCancellationRequested();
                    if (!await Owner.Launcher.LaunchUriAsync(uri))
                        throw new InvalidOperationException("Could not open your browser.");
                });
            }, Token);
            await ReloadAsync("Signed in for " + Agent.Name + ".");
        }));
    }
}
