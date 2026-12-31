using System.Diagnostics;
using QRCoder;
using QwenPaw.Host;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task MobileAsync(string[] args)
    {
        if (args is [] or ["status"] && !MobileAccess.Configured)
        {
            Json(new { configured = false, enrolled = false, running = false, keyVariable = MobileAccess.KeyName });
            return;
        }
        var mobile = host.Mobile;
        var client = mobile.Client;
        switch (args)
        {
            case [] or ["status"]:
                Json(new { configured = true, platform = mobile.Platform, relay = mobile.Relay, status = client.Status });
                return;
            case ["enroll", .. var label] when label.Length > 0:
                Json(await mobile.EnrollAsync(string.Join(' ', label), (link, stop) =>
                {
                    stop.ThrowIfCancellationRequested();
                    Console.Error.WriteLine($"Complete sign-in at {mobile.Platform} in your browser. Press Ctrl+C to cancel.");
                    using var process = Process.Start(new ProcessStartInfo(link.AbsoluteUri) { UseShellExecute = true });
                    return Task.CompletedTask;
                }, token));
                return;
            case ["bind"]:
                Json(await client.BindAsync(token));
                return;
            case ["new", var provider, .. var title]:
                var chat = mobile.CreateChat(agentId, provider, title.Length == 0 ? "Mobile chat" : string.Join(' ', title));
                Json(new { chat.Id, chat.Name, chat.ProviderId });
                return;
            case ["list"]:
                Json(mobile.Chats(agentId).Select(c => new { c.Id, c.Name, c.ProviderId, c.UpdatedAt }));
                return;
            case ["connect", var chatId]:
                var target = mobile.Chats(agentId).SingleOrDefault(c => c.Id == chatId) ??
                    throw new ArgumentException("Choose a chat from mobile list.");
                Console.Error.WriteLine($"Sharing only {Clean(target.Name)} using {target.ProviderId} on {mobile.Relay}. " +
                    "Tools are off. Press Ctrl+C to disconnect.");
                await mobile.ConnectAsync(agentId, chatId, token);
                return;
            case ["login"]:
                if (Console.IsInputRedirected || Console.IsOutputRedirected || Console.IsErrorRedirected)
                    throw new InvalidOperationException("Use an interactive terminal or Connections → Mobile in the desktop app.");
                Console.WriteLine("This signs the phone in to your full Platform account. Only confirm a trusted phone.");
                var approved = await mobile.SignInPhoneAsync((link, _) =>
                {
                    using var data = QRCodeGenerator.GenerateQrCode(link.Url.AbsoluteUri, QRCodeGenerator.ECCLevel.M);
                    using var qr = new AsciiQRCode(data);
                    Console.WriteLine(qr.GetGraphicSmall());
                    Console.WriteLine("Scan and continue on the phone. Press Ctrl+C to cancel.");
                    return Task.FromResult(true);
                }, async (status, stop) =>
                {
                    Console.WriteLine($"Check the digits on your phone. Computer shows {status.VerificationCode}.");
                    Console.Write("Enter the six matching digits to confirm, or press Enter to cancel. ");
                    return await Console.In.ReadLineAsync(stop) == status.VerificationCode;
                }, token);
                Print(approved ? "Phone signed in." : "Phone sign-in cancelled.");
                return;
            case ["logout"]:
                Print(await client.LogoutAsync(token) ? "Platform session ended. The node stays enrolled." :
                    "Local account signed out. Check Platform sessions for remote cleanup.");
                return;
            case ["revoke", "--confirm"]:
                Print(await mobile.RevokeAsync(token) ? "Disconnected the node." :
                    "Local binding removed. Check the Platform node and session lists for remote cleanup.");
                return;
            default:
                throw new ArgumentException("Use mobile status, enroll, bind, new, list, connect, login, logout or revoke --confirm.");
        }
    }
}
