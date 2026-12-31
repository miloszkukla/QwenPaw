using System.Text.Json;
using System.Text.Json.Serialization;

namespace QwenPaw.ComputerUse;

/// <summary>Stable error code, without tool input, helper diagnostics or native identifiers.</summary>
public sealed class ComputerUseException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Issued exclusively by the local chat host. A turn must have a fresh ID.</summary>
public sealed record DesktopChat(string ProfileId, string AgentId, string SessionId, string TurnId,
    bool IsLocalDesktop, bool OwnerInitiated);

public enum AppDecision { Deny, AllowOnce, AllowSession, AllowAlways }

/// <summary>Show the full application path in trusted local UI. Treat all application labels as untrusted text.</summary>
public sealed record AppApproval(DesktopChat Chat, string Action, string AppId, string DisplayName,
    string Path, string Risk, string Warning)
{
    public override string ToString() => "Computer Use approval";
}

public sealed record AppGrant(string ProfileId, string AgentId, string HelperSha256, string AppId, string DisplayName);

public delegate ValueTask<AppDecision> AppApprovalHandler(AppApproval request, CancellationToken ct);

/// <summary>Optional local host policy. Only a discovered, individually approved application is passed.</summary>
public delegate ValueTask AppLaunchHandler(AppApproval application, CancellationToken ct);

public sealed record ComputerUseImage(string Id, string MediaType,
    [property: JsonIgnore] ReadOnlyMemory<byte> Bytes)
{
    public override string ToString() => "Computer Use image";
}

public sealed record ComputerUseResult(bool Success, string Text, IReadOnlyList<ComputerUseImage> Images)
{
    public override string ToString() => $"Computer Use result (success={Success})";
}

internal interface IHelperLease : IAsyncDisposable
{
    Stream Channel { get; }
    string Capability { get; }
    void Abort();
}

internal sealed record NativeApproval(string RequestId, string AppId, string DisplayName, string Path,
    string Risk, string Warning);

internal sealed record ToolCommand(string Action, string Method, JsonElement Parameters, int DeadlineMs,
    int Cost, bool RequiresObservation)
{
    public override string ToString() => $"Computer Use action ({Action})";
}
