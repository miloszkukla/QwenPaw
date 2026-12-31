using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.RemoteAccess;

public enum RemoteChatOperation { ListChats, ReadChat, ReadMessages, ReadStatus, SendText, StopRun }

/// <summary>Profile, account and node come from the binding. Authorize the requested agent, chat and run locally.</summary>
public sealed record RemoteChatRequest(string ProfileId, string AccountId, Guid NodeId, string RequestId,
    string AgentId, RemoteChatOperation Operation, string? ChatId = null, string? Text = null,
    string? ExpectedRunId = null, int? Limit = null, string? Before = null, string? RelayRunId = null)
{
    public override string ToString() => $"Remote chat request ({Operation})";
}

/// <summary>Return null to reject. The host must enforce ownership, tool policy and idempotency before starting work.</summary>
public delegate ValueTask<RemoteChatResponse?> RemoteChatHandler(RemoteChatRequest request, CancellationToken ct);

public sealed record RemoteChatResponse(int Status, string ContentType, IAsyncEnumerable<ReadOnlyMemory<byte>> Body,
    string? RunId = null)
{
    public static RemoteChatResponse Json<T>(T value, int status = 200) =>
        new(status, "application/json", Serialize(value));

    private static async IAsyncEnumerable<ReadOnlyMemory<byte>> Serialize<T>(T value)
    {
        await Task.CompletedTask;
        yield return JsonSerializer.SerializeToUtf8Bytes(value);
    }
}

public sealed record RemoteAccessStatus(bool Enrolled, bool SignedIn, bool IsRunning, bool RecoveryRequired,
    Guid? NodeId, string? AccountId, string? Name);

public sealed record RemoteEnrollment([property: JsonIgnore] Uri AuthorizationUrl, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "Pending remote enrollment";
}

public sealed record RemoteMobileLogin(Guid RequestId, [property: JsonIgnore] Uri Url, DateTimeOffset ExpiresAt)
{
    public override string ToString() => "Pending mobile login";
}

public sealed record RemoteMobileStatus(Guid RequestId, string Status, string? DeviceName,
    [property: JsonIgnore] string? VerificationCode, DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"Mobile login ({Status})";
}
