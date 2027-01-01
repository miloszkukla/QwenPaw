using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Chrome;

internal sealed record ChromeTarget(int TabId, string Origin, string DocumentId)
{
    internal static ChromeTarget Parse(JsonElement frame)
    {
        if (frame.Text("type") != "hello" || frame.Number("protocolVersion") != ChromeWire.Version ||
            frame.Text("entryId") != ChromePackage.ExtensionId || frame.Number("tabId") is not > 0 ||
            !Guid.TryParse(frame.Text("documentId"), out var document) || document == Guid.Empty)
            throw ChromeWire.Invalid();
        string origin = frame.Text("origin");
        if (new ChromeOptions(origin).Validate().Origin != origin)
            throw ChromeWire.Invalid();
        return new(frame.Number("tabId"), origin, frame.Text("documentId"));
    }

    private byte[] Proof(byte[] key, string role, string client, string server)
    {
        string data = FormattableString.Invariant($"QwenPaw-Visible-v2\n{role}\n{client}\n{server}\n{TabId}\n{Origin}\n{DocumentId}");
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
    }

    // The local endpoint name is public. Prove possession of the one-use code in both directions
    // and bind that exchange to this exact tab, document and origin.
    internal async Task AuthenticateAsync(Stream pipe, byte[] key, CancellationToken token)
    {
        string client = Guid.NewGuid().ToString("N");
        await ChromeWire.WriteAsync(pipe, new
        {
            type = "hello",
            protocolVersion = ChromeWire.Version,
            entryId = ChromePackage.ExtensionId,
            tabId = TabId,
            origin = Origin,
            documentId = DocumentId,
            nonce = client
        }, token).ConfigureAwait(false);
        var challenge = await ChromeWire.ReadAsync(pipe, token).ConfigureAwait(false);
        challenge.Require("type", "nonce", "proof");
        string server = challenge.Text("nonce");
        if (challenge.Text("type") != "challenge" || !Guid.TryParseExact(server, "N", out _) ||
            !CryptographicOperations.FixedTimeEquals(Proof(key, "server", client, server), ChromeWire.Decode(challenge.Text("proof"))))
            throw ChromeWire.Invalid();
        await ChromeWire.WriteAsync(pipe, new
        {
            type = "confirm",
            proof = ChromeWire.Encode(Proof(key, "client", client, server))
        }, token).ConfigureAwait(false);
    }

    internal static async Task<ChromeTarget> AcceptAsync(Stream pipe, byte[] key, string origin, CancellationToken token)
    {
        var request = await ChromeWire.ReadAsync(pipe, token).ConfigureAwait(false);
        request.Require("type", "protocolVersion", "entryId", "tabId", "origin", "documentId", "nonce");
        var target = Parse(request);
        string client = request.Text("nonce");
        if (target.Origin != origin || !Guid.TryParseExact(client, "N", out _))
            throw ChromeWire.Invalid();
        string server = Guid.NewGuid().ToString("N");
        await ChromeWire.WriteAsync(pipe, new
        {
            type = "challenge",
            nonce = server,
            proof = ChromeWire.Encode(target.Proof(key, "server", client, server))
        }, token).ConfigureAwait(false);
        var confirm = await ChromeWire.ReadAsync(pipe, token).ConfigureAwait(false);
        confirm.Require("type", "proof");
        if (confirm.Text("type") != "confirm" ||
            !CryptographicOperations.FixedTimeEquals(target.Proof(key, "client", client, server), ChromeWire.Decode(confirm.Text("proof"))))
            throw ChromeWire.Invalid();
        return target;
    }
}