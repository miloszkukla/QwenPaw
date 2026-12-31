using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.Authorization;

/// <summary>One authenticated entry per OAuth key, including revision-only sign-out records.</summary>
internal static class EncryptedEntry
{
    internal const int TagLength = 16;
    private const int NonceLength = 12;
    private const int MaxPayload = 256 * 1024;
    private static ReadOnlySpan<byte> Magic => "QAO1"u8;
    private static int Offset => Magic.Length + NonceLength + TagLength;

    private static readonly JsonSerializerOptions Strict = new()
    {
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    // OAuthGrant deliberately omits its secrets from normal JSON. This private shape is used only in memory.
    private sealed record Payload(long Revision, Credential? Grant);

    private sealed record Credential(string BindingId, Uri Issuer, Uri TokenEndpoint, string ClientId,
        string Scope, DateTimeOffset? ExpiresAt, string AccessToken, string? RefreshToken)
    {
        public override string ToString() => "OAuth credential (private)";
    }

    private static byte[] AssociatedData(string stableId) =>
        Encoding.ASCII.GetBytes("QwenPaw.Authorization/QAO1/" + stableId);

    private static void Validate(OAuthGrant grant)
    {
        if (string.IsNullOrEmpty(grant.BindingId) || grant.BindingId.Length > 256 || grant.ClientId.Length > 2048 ||
            grant.Scope.Length > 4096 || grant.ClientId.Any(char.IsControl))
            throw new InvalidDataException();
        OAuthContext.Endpoint(grant.Issuer);
        OAuthContext.RequireOrigin(grant.TokenEndpoint, grant.Issuer);
        OAuthContext.NormalizeScope(grant.Scope);
        OAuthContext.Secret(grant.AccessToken, bearer: true);
        if (grant.RefreshToken != null)
            OAuthContext.Secret(grant.RefreshToken);
    }

    internal static bool ValidSize(long length) => length > Offset && length <= Offset + MaxPayload;

    internal static byte[] Seal(AesGcm cipher, string stableId, long revision, OAuthGrant? grant)
    {
        Credential? credential = null;
        if (grant != null)
        {
            Validate(grant);
            credential = new(grant.BindingId, grant.Issuer, grant.TokenEndpoint, grant.ClientId, grant.Scope,
                grant.ExpiresAt, grant.AccessToken, grant.RefreshToken);
        }
        var plaintext = new ArrayBufferWriter<byte>(MaxPayload);
        try
        {
            using (var writer = new Utf8JsonWriter(plaintext))
                JsonSerializer.Serialize(writer, new Payload(revision, credential), Strict);
            if (plaintext.WrittenCount > MaxPayload)
                throw new InvalidDataException();
            byte[] entry = new byte[Offset + plaintext.WrittenCount];
            Magic.CopyTo(entry);
            var nonce = entry.AsSpan(Magic.Length, NonceLength);
            RandomNumberGenerator.Fill(nonce);
            cipher.Encrypt(nonce, plaintext.WrittenSpan, entry.AsSpan(Offset),
                entry.AsSpan(Offset - TagLength, TagLength), AssociatedData(stableId));
            return entry;
        }
        finally
        {
            plaintext.Clear();
        }
    }

    internal static TokenSnapshot Open(AesGcm cipher, string stableId, ReadOnlySpan<byte> entry)
    {
        if (!ValidSize(entry.Length) || !entry.StartsWith(Magic))
            throw new InvalidDataException();
        byte[] plaintext = new byte[entry.Length - Offset];
        try
        {
            cipher.Decrypt(entry.Slice(Magic.Length, NonceLength), entry[Offset..],
                entry.Slice(Offset - TagLength, TagLength), plaintext, AssociatedData(stableId));
            var payload = JsonSerializer.Deserialize<Payload>(plaintext, Strict);
            if (payload is not { Revision: > 0 })
                throw new InvalidDataException();
            if (payload.Grant is not { } value)
                return new(payload.Revision, null);
            var grant = new OAuthGrant(value.BindingId, value.Issuer, value.TokenEndpoint, value.ClientId,
                value.Scope, value.ExpiresAt, value.AccessToken, value.RefreshToken);
            Validate(grant);
            return new(payload.Revision, grant);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}