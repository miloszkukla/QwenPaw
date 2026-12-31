using System.Text.Json;
using static QwenPaw.RemoteAccess.RemotePlatform;

namespace QwenPaw.RemoteAccess;

public sealed partial class RemoteAccessClient
{
    private sealed record MobileLease(Guid RequestId, DateTimeOffset ExpiresAt, bool ApprovalAttempted = false);
    private MobileLease? _mobile;

    private DateTimeOffset Expiry(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("expires_at", out var value) ||
            value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double seconds) ||
            !double.IsFinite(seconds) || seconds is < 0 or > 253402300799) throw Invalid();
        var expiry = DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000));
        if (expiry <= _clock.GetUtcNow()) throw new InvalidOperationException("The mobile login expired.");
        return expiry;
    }

    private MobileLease CheckMobile(Guid id)
    {
        if (_mobile == null || _mobile.RequestId != id || _mobile.ExpiresAt <= _clock.GetUtcNow())
            throw new InvalidOperationException("Unknown or expired mobile login request.");
        return _mobile;
    }

    /// <summary>Create one sensitive account-login link. Never expose this URL to the relay.</summary>
    public Task<RemoteMobileLogin> CreateMobileLoginAsync(CancellationToken ct = default) =>
        LockedAsync(async token =>
        {
            if (_mobile != null && _mobile.ExpiresAt > _clock.GetUtcNow())
                throw new InvalidOperationException("Finish or cancel the pending mobile login first.");
            Guid node = RequireNode().NodeId!.Value;
            var binding = await ActiveSessionAsync(token);
            var data = await _platform.AccountAsync(HttpMethod.Post, Mobile, binding.Session!.Access,
                new { node_id = node }, token);
            Guid id = Id(data, "request_id");
            var expiry = Expiry(data);
            var ticket = Uri.EscapeDataString(Text(data, "ticket"));
            var url = new Uri(_origin, $"/m/?node_id={node:D}#ticket={ticket}");
            _mobile = new(id, expiry);
            return new RemoteMobileLogin(id, url, expiry);
        }, ct);

    public Task<RemoteMobileStatus> GetMobileStatusAsync(Guid requestId, CancellationToken ct = default) =>
        LockedAsync(async token =>
        {
            CheckMobile(requestId);
            var binding = await ActiveSessionAsync(token);
            return await ReadMobileAsync(requestId, binding.Session!.Access, token);
        }, ct);

    private async Task<RemoteMobileStatus> ReadMobileAsync(Guid id, string access, CancellationToken ct)
    {
        var lease = CheckMobile(id);
        var data = await _platform.AccountAsync(HttpMethod.Get, $"{Mobile}/{id:D}", access, null, ct);
        string status = Text(data, "status", 32);
        if (status is not ("created" or "claimed" or "approved" or "exchanged") ||
            data.TryGetProperty("request_id", out _) && Id(data, "request_id") != id) throw Invalid();
        string? code = status == "claimed" ? Text(data, "verification_code", 6) : null;
        if (code != null && (code.Length != 6 || !code.All(char.IsAsciiDigit))) throw Invalid();
        string? device = data.TryGetProperty("device_name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString() : null;
        if (device != null && (device.Length > 256 || device.Any(char.IsControl))) throw Invalid();
        var expiry = Expiry(data);
        if (expiry > lease.ExpiresAt) expiry = lease.ExpiresAt;
        _mobile = status == "exchanged" ? null : lease with { ExpiresAt = expiry };
        return new(id, status, device, code, expiry);
    }

    public Task ApproveMobileLoginAsync(Guid requestId, string verificationCode, CancellationToken ct = default) =>
        LockedAsync(async token =>
        {
            if (CheckMobile(requestId).ApprovalAttempted)
                throw new InvalidOperationException("Mobile approval was already submitted.");
            var binding = await ActiveSessionAsync(token);
            string access = binding.Session!.Access;
            var current = await ReadMobileAsync(requestId, access, token);
            if (current.VerificationCode == null || !Equal(verificationCode, current.VerificationCode))
                throw new InvalidOperationException("Mobile verification failed.");
            _mobile = CheckMobile(requestId) with { ApprovalAttempted = true };
            await _platform.AccountAsync(HttpMethod.Post, $"{Mobile}/{requestId:D}/approve", access,
                new { verification_code = verificationCode }, token);
            return true;
        }, ct);

    public Task<bool> CancelMobileLoginAsync(Guid requestId, CancellationToken ct = default) =>
        LockedAsync(async token =>
        {
            CheckMobile(requestId);
            var binding = await ActiveSessionAsync(token);
            if (!await DeleteAsync($"{Mobile}/{requestId:D}", binding.Session!.Access, token)) return false;
            _mobile = null;
            return true;
        }, ct);

    public Task<bool> LogoutAsync(CancellationToken ct = default) => LockedAsync(async token =>
    {
        if (_unsaved != null) throw new InvalidOperationException("Save or revoke the pending binding first.");
        _pending = null;
        if (_current is not { Session: { } login } binding) return true;
        Save(binding with { Session = null });
        var mobile = _mobile;
        _mobile = null;
        bool canceled = mobile == null || await DeleteAsync($"{Mobile}/{mobile.RequestId:D}", login.Access, token);
        return await _platform.LogoutAsync(login, token) && canceled;
    }, ct);
}
