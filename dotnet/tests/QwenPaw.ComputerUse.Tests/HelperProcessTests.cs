using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.ComputerUse.Tests;

public sealed class HelperProcessTests
{
    private const string Ready = "QWENPAW_COMPUTER_USE_READY ";
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static string Fixture(string file) =>
        Path.Combine(OperatingSystem.IsWindows() ? @"C:\fixtures" : "/fixtures", file);

    [Fact]
    public void OnlyAnAbsoluteHelperBinaryAndASha256PinAreAccepted()
    {
        string helper = Fixture("qwenpaw-computer-use-helper");
        string pin = new('a', 64);
        HelperProcess.ValidatePath(helper, pin, windows: false);
        HelperProcess.ValidatePath(helper + ".exe", pin, windows: true);
        foreach (var path in new[] { "qwenpaw-computer-use-helper", helper + ".cmd", helper + ".exe",
            Fixture("other"), Fixture("bad\nname"), Fixture("../qwenpaw-computer-use-helper") })
            Assert.Throws<ComputerUseException>(() => HelperProcess.ValidatePath(path, pin, windows: false));
        foreach (var invalid in new[] { "", pin[..63], pin + "0", new string('x', 64) })
            Assert.Throws<ComputerUseException>(() => HelperProcess.ValidatePath(helper, invalid, windows: false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChecksSyntheticNativeImageHeaderAndCompleteDigest(bool windows)
    {
        var image = new byte[128];
        if (windows)
        {
            "MZ"u8.CopyTo(image);
            BinaryPrimitives.WriteInt32LittleEndian(image.AsSpan(60), 96);
            "PE\0\0"u8.CopyTo(image.AsSpan(96));
        }
        else BinaryPrimitives.WriteUInt32BigEndian(image, 0xcffaedfe);
        string pin = Convert.ToHexString(SHA256.HashData(image));
        using var valid = new MemoryStream(image);
        await HelperProcess.VerifyImageAsync(valid, pin, windows, Token);
        image[^1] ^= 1;
        using var changed = new MemoryStream(image);
        var mismatch = await Assert.ThrowsAsync<ComputerUseException>(() =>
            HelperProcess.VerifyImageAsync(changed, pin, windows, Token));
        Assert.Equal("helper_pin_mismatch", mismatch.Code);
        image[0] = (byte)'#';
        using var script = new MemoryStream(image);
        var error = await Assert.ThrowsAsync<ComputerUseException>(() =>
            HelperProcess.VerifyImageAsync(script, Convert.ToHexString(SHA256.HashData(image)), windows, Token));
        Assert.Equal("helper_invalid", error.Code);
    }

    [Fact]
    public void DirectArgumentsHaveNoCapabilityAndNoInheritedCredentials()
    {
        const string endpoint = "qwenpaw-cu-synthetic";
        string path = Fixture("qwenpaw-computer-use-helper");
        var mac = HelperProcess.StartInfo(path, endpoint, null);
        var win = HelperProcess.StartInfo(path + ".exe", endpoint, @"C:\Windows");
        foreach (var options in new[] { mac, win })
        {
            Assert.False(options.UseShellExecute);
            Assert.True(options.RedirectStandardInput && options.RedirectStandardError && options.RedirectStandardOutput);
            Assert.Equal(new[] { "serve", "--pipe", endpoint }, options.ArgumentList);
            Assert.Equal("", options.Arguments);
            Assert.Equal(Path.GetDirectoryName(options.FileName), options.WorkingDirectory);
            string? capability = options.Environment["QWENPAW_CU_CAPABILITY"];
            Assert.NotNull(capability);
            Assert.Equal(32, Convert.FromHexString(capability).Length);
            Assert.DoesNotContain(capability, options.ArgumentList);
        }
        Assert.NotEqual(mac.Environment["QWENPAW_CU_CAPABILITY"], win.Environment["QWENPAW_CU_CAPABILITY"]);
        Assert.Equal(new[] { "QWENPAW_CU_CAPABILITY", "QWENPAW_CU_HOST_PID" }, mac.Environment.Keys.Order());
        Assert.Equal(new[] { "QWENPAW_CU_CAPABILITY", "SystemRoot" }, win.Environment.Keys.Order());
    }

    [Fact]
    public async Task ReadinessRequiresABoundedCompleteLineWithProtocolTwo()
    {
        using var ready = new Fragments(Ready + "{\"protocol_version\":2}\r\n");
        await HelperProcess.ReadyAsync(ready, Token);
        foreach (string value in new[] { "", "wrong\n", Ready + "bad JSON\n", Ready + "{}\n",
            Ready + "{\"protocol_version\":2}", Ready + "{\"protocol_version\":\"2\"}\n",
            Ready + "{\"protocol_version\":2,\"protocol_version\":2}\n", new string('x', 4096) + "\n" })
        {
            using var invalid = new MemoryStream(Encoding.UTF8.GetBytes(value));
            var error = await Assert.ThrowsAsync<ComputerUseException>(() => HelperProcess.ReadyAsync(invalid, Token));
            Assert.Equal("helper_not_ready", error.Code);
            Assert.InRange(invalid.Position, 0, 4096);
        }
        using var wrong = new Fragments(Ready + "{\"protocol_version\":1}\n");
        var stale = await Assert.ThrowsAsync<ComputerUseException>(() => HelperProcess.ReadyAsync(wrong, Token));
        Assert.Equal("protocol_mismatch", stale.Code);
        using var blocked = new Fragments("");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            HelperProcess.ReadyAsync(blocked, new CancellationToken(canceled: true)));
    }

    [Fact]
    public void PeerMustBeTheLiveChildAndBelongToTheSameUser()
    {
        HelperDesktop.VerifyPeer(20, 20, true, false);
        foreach (var (pid, peer, sameOwner, exited) in new[]
        {
            (0, 0, true, false), (20, 42, true, false), (20, 20, false, false), (20, 20, true, true)
        })
        {
            var error = Assert.Throws<ComputerUseException>(() => HelperDesktop.VerifyPeer(pid, peer, sameOwner, exited));
            Assert.Equal("helper_peer_mismatch", error.Code);
        }
    }

    [Fact]
    public async Task AbortCutsOffAccessImmediatelyAndConcurrentDisposalWaitsForExit()
    {
        var child = new SyntheticChild();
        var desktop = new Reservation();
        var lease = new HelperLease(child, desktop, "synthetic");
        using var channel = new MemoryStream();
        lease.Attach(channel);
        Assert.Same(channel, lease.Channel);
        lease.Abort();
        Assert.True(child.Killed);
        Assert.False(channel.CanRead);
        Assert.Empty(lease.Capability);
        Assert.Throws<ComputerUseException>(() => lease.Channel);
        var first = lease.DisposeAsync().AsTask();
        var second = lease.DisposeAsync().AsTask();
        Assert.False(first.IsCompleted);
        Assert.False(second.IsCompleted);
        Assert.Equal(0, desktop.Released);
        child.HasExited = true;
        child.Exit.TrySetResult();
        await Task.WhenAll(first, second).WaitAsync(Token);
        Assert.True(child.Disposed);
        Assert.Equal(1, desktop.Released);
    }

    [Fact]
    public async Task UnconfirmedExitRetainsOwnershipUntilARetryConfirmsIt()
    {
        var child = new SyntheticChild { RefuseKill = true };
        var desktop = new Reservation();
        var lease = new HelperLease(child, desktop, "synthetic");
        child.Exit.TrySetResult();
        var failure = await Assert.ThrowsAsync<ComputerUseException>(() => lease.DisposeAsync().AsTask());
        Assert.Equal("helper_exit_unconfirmed", failure.Code);
        Assert.False(child.Disposed);
        Assert.Equal(0, desktop.Released);
        using var late = new MemoryStream();
        Assert.Throws<ComputerUseException>(() => lease.Attach(late));
        Assert.False(late.CanRead);
        child.HasExited = true;
        await lease.DisposeAsync();
        Assert.True(child.Disposed);
        Assert.Equal(1, desktop.Released);
    }

    private sealed class Fragments(string text) : MemoryStream(Encoding.UTF8.GetBytes(text))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 3)], cancellationToken);
    }

    private sealed class Reservation : IDisposable
    {
        internal int Released;
        public void Dispose() => Released++;
    }

    private sealed class SyntheticChild : IHelperChild
    {
        internal bool RefuseKill, Killed, Disposed;
        internal readonly TaskCompletionSource Exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool HasExited { get; set; }
        public void Kill()
        {
            if (RefuseKill) throw new InvalidOperationException();
            Killed = true;
        }
        public Task WaitForExitAsync(CancellationToken ct) => Exit.Task.WaitAsync(ct);
        public void Dispose() => Disposed = true;
    }
}
