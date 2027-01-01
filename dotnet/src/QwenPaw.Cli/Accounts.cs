using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using QwenPaw.Authorization;
using QwenPaw.Core;
using QwenPaw.Harness;
using QwenPaw.Host;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task AuthAsync(List<string> args)
    {
        if (args is not ["model" or "mcp", var source, var action, ..])
            throw new ArgumentException("Choose auth model or auth mcp, a source ID and a login operation.");
        bool mcp = args[0] == "mcp";
        var id = Agent.Id;
        PawHost.ValidateId(source);
        if (!mcp && Store.Providers().Any(p => p.Id == source && p.Kind == ProviderKind.Codex))
        {
            if (args.Count != 3 || action != "status")
                throw new ArgumentException("Manage this login in the Codex CLI. Use codex login or codex logout.");
            var login = await host.Models.CheckCodexLoginAsync(token);
            Json(new
            {
                provider_id = source,
                source = "codex_cli",
                status = login switch
                {
                    CodexLoginStatus.ChatGpt or CodexLoginStatus.ApiKey => "signed_in",
                    CodexLoginStatus.SignedOut => "signed_out",
                    CodexLoginStatus.MissingCli => "missing_cli",
                    _ => "inconclusive"
                },
                method = login switch
                {
                    CodexLoginStatus.ChatGpt => "chatgpt",
                    CodexLoginStatus.ApiKey => "api_key",
                    _ => (string?)null
                }
            });
            return;
        }
        var accounts = host.Accounts;
        if (args.Count == 3 && action == "status")
        {
            Json(new { accounts.Persistent, status = await accounts.StatusAsync(id, source, mcp, token) });
            return;
        }
        if (args.Count == 3 && action == "logout")
        {
            await accounts.SignOutAsync(id, source, mcp, token);
            return;
        }
        if (action != "login") throw new ArgumentException("Choose login, logout or status.");
        if (!accounts.Persistent)
            throw new InvalidOperationException("For CLI login, set QWENPAW_OAUTH_KEY to 32 random bytes in Base64. " +
                "Desktop sign-in also supports in-memory sessions.");
        args.RemoveRange(0, 3);
        OAuthOptions options;
        bool device = false;
        if (mcp)
        {
            var server = host.Connectors(id).SingleOrDefault(c => c.Name == source)
                ?? throw new ArgumentException("Choose a saved connector.");
            var client = Option(args, "--client");
            var issuer = Option(args, "--issuer");
            var scope = Option(args, "--scope");
            bool register = Flag(args, "--register");
            if (register == (client != null)) throw new ArgumentException("Choose --client or --register.");
            options = OAuthOptions.Mcp(id, source, new(server.Endpoint), client, scope,
                issuer == null ? null : new(issuer), register);
        }
        else
        {
            var provider = host.Provider(source);
            device = Flag(args, "--device");
            if (Option(args, "--config") is { } path)
            {
                await using var file = File.OpenRead(path);
                if (file.Length > 64 * 1024) throw new ArgumentException("Public client files are limited to 64 KiB.");
                var strict = new JsonSerializerOptions(PawHost.Json)
                {
                    AllowDuplicateProperties = false,
                    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
                };
                options = await JsonSerializer.DeserializeAsync<OAuthOptions>(file, strict, token)
                    ?? throw new ArgumentException("Choose a public OAuth client configuration.");
                if (options.Key?.Purpose != OAuthPurpose.Provider || options.Server == null)
                    throw new ArgumentException("Use a provider public client with explicit server metadata.");
            }
            else
            {
                if (!AccountAccess.IsOpenRouter(provider) || device)
                    throw new ArgumentException("Choose an OpenRouter provider or supply a public OAuth client file. Codex uses its CLI.");
                options = OAuthOptions.OpenRouter(id, source);
            }
        }
        if (args.Count != 0) throw new ArgumentException("See qwenpaw help for authorization flags.");
        static Task Open(Uri uri, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            Console.Error.WriteLine("Complete sign-in in your browser. Press Ctrl+C to cancel.");
            return Task.CompletedTask;
        }
        static Task Present(DevicePrompt prompt, CancellationToken stop)
        {
            stop.ThrowIfCancellationRequested();
            if (Console.IsErrorRedirected) throw new InvalidOperationException("Use an interactive console for device sign-in.");
            Console.Error.WriteLine($"Open {prompt.VerificationUri} and enter {Clean(prompt.UserCode)}.");
            return Task.CompletedTask;
        }
        Json(await accounts.SignInAsync(id, source, options, Open, token, device ? Present : null));
    }
}
