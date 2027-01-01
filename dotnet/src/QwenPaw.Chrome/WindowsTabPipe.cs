using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace QwenPaw.Chrome;

[SupportedOSPlatform("windows")]
internal sealed class WindowsTabPipe(string name) : ChromeListener
{
    private static readonly SecurityIdentifier Network = new(WellKnownSidType.NetworkSid, null);
    private NamedPipeServerStream? _waiting = Create(name);
    private bool _closed;

    private static SecurityIdentifier CurrentUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new UnauthorizedAccessException("Cannot identify the Windows account.");
    }

    private static NamedPipeServerStream Create(string name)
    {
        var user = CurrentUser();
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.SetOwner(user);
        acl.AddAccessRule(new PipeAccessRule(Network, PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, ChromeWire.Limit, ChromeWire.Limit, acl);
        try
        {
            CheckAccess(server.GetAccessControl(), user);
            return server;
        }
        catch { server.Dispose(); throw; }
    }

    // Check the descriptor of the already-open handle before exchanging any frames. Require the exact
    // owner and protected allow/deny rules on both ends, including the network-logon prohibition.
    internal static void CheckAccess(PipeSecurity acl, SecurityIdentifier user)
    {
        var rules = acl.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>().ToArray();
        if (!acl.AreAccessRulesProtected || acl.GetOwner(typeof(SecurityIdentifier)) != user ||
            rules.Length != 2 || rules.Any(r => r.IsInherited || r.PipeAccessRights != PipeAccessRights.FullControl) ||
            rules[0].AccessControlType != AccessControlType.Deny || rules[0].IdentityReference != Network ||
            rules[1].AccessControlType != AccessControlType.Allow || rules[1].IdentityReference != user)
            throw new UnauthorizedAccessException("The tab share requires a private pipe for the current Windows user.");
    }

    internal static async Task<Stream> ConnectLocalAsync(string name, CancellationToken token)
    {
        var user = CurrentUser();
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification);
        try
        {
            await client.ConnectAsync(1500, token).ConfigureAwait(false);
            CheckAccess(client.GetAccessControl(), user);
            return client;
        }
        catch { client.Dispose(); throw; }
    }

    internal override async ValueTask<Stream> AcceptAsync(CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(_closed, this);
        token.ThrowIfCancellationRequested();
        // Recreate only after a failed handshake has closed the previous instance. The caller
        // keeps the original pairing deadline and closes this listener after authentication.
        var connection = _waiting ??= Create(name);
        await connection.WaitForConnectionAsync(token).ConfigureAwait(false);
        _waiting = null;
        return connection;
    }

    public override void Dispose()
    {
        _closed = true;
        _waiting?.Dispose();
    }
}
