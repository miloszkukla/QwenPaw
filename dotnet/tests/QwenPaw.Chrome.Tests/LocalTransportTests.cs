using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace QwenPaw.Chrome.Tests;

public sealed class LocalTransportTests
{
    [Fact]
    public async Task AcceptedConnectionOutlivesListenerAndStillCarriesBothDirections()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = deadline.Token;
        byte[] key = RandomNumberGenerator.GetBytes(32);
        using var listener = ChromeListener.Open(key);
        var pending = listener.AcceptAsync(token);
        using var client = await ChromeListener.ConnectAsync(key, token);
        using var server = await pending;
        listener.Dispose();
        await ChromeWire.WriteAsync(client, new { type = "first" }, token);
        Assert.Equal("first", (await ChromeWire.ReadAsync(server, token)).Text("type"));
        await ChromeWire.WriteAsync(server, new { type = "second" }, token);
        Assert.Equal("second", (await ChromeWire.ReadAsync(client, token)).Text("type"));
    }

    [Fact]
    public async Task CancellationInterruptsAnIdleListener()
    {
        using var stop = new CancellationTokenSource();
        using var listener = ChromeListener.Open(RandomNumberGenerator.GetBytes(32));
        var pending = listener.AcceptAsync(stop.Token).AsTask();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void AnExistingListenerCannotBeTakenOver()
    {
        byte[] key = RandomNumberGenerator.GetBytes(32);
        using var listener = ChromeListener.Open(key);
        var error = Record.Exception(() => { using var other = ChromeListener.Open(key); });
        Assert.True(error is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException,
            error?.ToString() ?? "A second listener obtained the same name.");
    }

    private sealed class WindowsPipeFactAttribute : FactAttribute
    {
        public WindowsPipeFactAttribute()
        {
            if (!OperatingSystem.IsWindows()) Skip = "Windows pipe access controls";
        }
    }

    [WindowsPipeFact]
    [SupportedOSPlatform("windows")]
    public void OnlyTheCurrentUserAndExplicitNetworkDenialAreAccepted()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var network = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var other = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        if (other == user) other = new SecurityIdentifier(WellKnownSidType.LocalServiceSid, null);
        var acl = new PipeSecurity();
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsTabPipe.CheckAccess(acl, user));
        acl.AddAccessRule(new PipeAccessRule(network, PipeAccessRights.FullControl, AccessControlType.Deny));
        WindowsTabPipe.CheckAccess(acl, user);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsTabPipe.CheckAccess(acl, other));
        acl.SetOwner(other);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsTabPipe.CheckAccess(acl, user));
        acl.SetOwner(user);
        acl.SetAccessRuleProtection(false, true);
        Assert.Throws<UnauthorizedAccessException>(() => WindowsTabPipe.CheckAccess(acl, user));
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new PipeAccessRule(other, PipeAccessRights.Read, AccessControlType.Allow));
        Assert.Throws<UnauthorizedAccessException>(() => WindowsTabPipe.CheckAccess(acl, user));
    }

    [WindowsPipeFact]
    [SupportedOSPlatform("windows")]
    public async Task ClientChecksTheConnectedHandlesDescriptorBeforeSharingAnyFrames()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var key = RandomNumberGenerator.GetBytes(32);
        using var ordinary = new NamedPipeServerStream(ChromeWire.LocalName(key), PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var pending = ordinary.WaitForConnectionAsync(deadline.Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ChromeListener.ConnectAsync(key, deadline.Token));
        await pending;
        Assert.Equal(-1, await Task.Run(ordinary.ReadByte, deadline.Token).WaitAsync(deadline.Token));
    }
}
