using System.Text.Json;
using QwenPaw.Core;
using Xunit;
using static QwenPaw.Chrome.Tests.ChromeFixture;

namespace QwenPaw.Chrome.Tests;

public sealed class SessionTests
{
    [Fact]
    public async Task DisabledByDefaultAndPairsOnlyWithOneMatchingLocalChat()
    {
        await using var f = new ChromeFixture();
        Assert.Equal(ChromeState.Disabled, f.Bridge.Status.State);
        Assert.Empty(f.Bridge.BindTools(f.Chat));
        foreach (var chat in new[]
        {
            f.Chat with { Source = "mobile" }, f.Chat with { UserId = "other" },
            f.Chat with { Channel = "acp" }, f.Chat with { Archived = true },
            f.Chat with { AgentId = "" }, f.Chat with { StorageId = "" }, f.Chat with { SessionId = "" }
        })
            Assert.Throws<ArgumentException>(() => f.Bridge.Enable(chat, new(Origin)));

        f.Enable();
        Assert.Equal(ChromeState.Pairing, f.Bridge.Status.State);
        Assert.Null(f.Bridge.Status.TabId);
        Assert.Equal(Origin, f.Bridge.Status.Origin);
        Assert.Equal(f.Chat.Id, f.Bridge.Status.ChatId);
        Assert.Equal(f.Chat.AgentId, f.Bridge.Status.AgentId);
        Assert.Equal(f.Pairing.ExpiresAt, f.Bridge.Status.ExpiresAt);
        Assert.True(f.Binding.Delegates);
        Assert.False(f.Binding.Definition.RequiresApproval); // Mandatory approval lives in the foreground Chrome popup.
        Assert.Null(f.Binding.OffloadTimeout);
        Assert.Equal("chrome_tab", f.Binding.Definition.Name);
        Assert.DoesNotContain(f.Pairing.Code, f.Pairing.ToString());
        Assert.DoesNotContain(f.Pairing.Code, JsonSerializer.Serialize(f.Pairing));
        Assert.DoesNotContain(f.Pairing.Code, JsonSerializer.Serialize(f.Bridge.Status));
        Assert.Throws<InvalidOperationException>(() => f.Bridge.Enable(f.Chat, new(Origin)));
        foreach (var other in new[]
        {
            f.Chat with { AgentId = "other" }, f.Chat with { SessionId = "other" },
            f.Chat with { Id = "other" }, f.Chat with { StorageId = "other" },
            f.Chat with { Source = "remote" }, f.Chat with { Archived = true }
        })
            Assert.Empty(f.Bridge.BindTools(other));
        await f.ConnectAsync();
        Assert.Equal(ChromeState.Connected, f.Bridge.Status.State);
        Assert.Equal(Tab, f.Bridge.Status.TabId);
    }

    [Theory]
    [InlineData("current_surface")]
    [InlineData("scroll_down")]
    [InlineData("scroll_up")]
    [InlineData("read_selection")]
    public async Task ActionCanBeginBeforePairingAndNeedsExplicitConfirmation(string action)
    {
        await using var f = new ChromeFixture();
        f.Enable();
        var call = Call(action);
        var task = f.Binding.Execute(call, f.Token);
        Assert.False(task.IsCompleted);
        Assert.Equal(action, f.Bridge.Status.PendingAction);
        await f.ConnectAsync();
        var request = await f.CommandAsync(action);
        Assert.Equal(ChromeState.Pending, f.Bridge.Status.State);
        Assert.Equal(action, f.Bridge.Status.PendingAction);
        Assert.True((await f.Run()).IsError);
        Assert.False(task.IsCompleted);
        string commit = await f.CommitAsync(request);
        Assert.False(task.IsCompleted);
        object body = action == "read_selection" ? new { text = "Selected 计划" } : new { width = 1220, height = 800, percent = 15 };
        await f.ReceiptAsync(request, new { status = "approved", commitId = commit, value = body });
        var result = await task;
        Assert.False(result.IsError, result.Text);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.Equal(call.Name, result.ToolName);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Contains(action == "read_selection" ? "Selected 计划" : "1220", result.Text);
        Assert.Contains(Origin, result.Text);
        Assert.Null(f.Bridge.Status.PendingAction);
        Assert.Equal(ChromeState.Connected, f.Bridge.Status.State);
        Assert.DoesNotContain(commit, result.Text);
    }

    [Fact]
    public async Task DeclineIsFinalAndTheNextActionRequiresAnotherDecision()
    {
        await using var f = new ChromeFixture();
        f.Enable();
        await f.ConnectAsync();
        var first = f.Run();
        var request = await f.CommandAsync();
        await f.ReceiptAsync(request, new { status = "declined" });
        var denied = await first;
        Assert.True(denied.IsError);
        Assert.Contains("declined", denied.Text);
        var next = f.Run();
        var second = await f.CommandAsync();
        Assert.NotEqual(request.Text("commandId"), second.Text("commandId"));
        Assert.NotEqual(request.Text("commandFingerprint"), second.Text("commandFingerprint"));
        await f.ApproveAsync(request);
        Assert.True((await next).IsError);
        Assert.Equal(ChromeState.Disconnected, f.Bridge.Status.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationRevokesTheGrantEvenWhileWaitingToPair(bool connected)
    {
        await using var f = new ChromeFixture();
        f.Enable();
        if (connected) await f.ConnectAsync();
        using var stop = new CancellationTokenSource();
        var task = f.Run(token: stop.Token);
        if (connected) await f.CommandAsync();
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(ChromeState.Disconnected, f.Bridge.Status.State);
        Assert.Empty(f.Bridge.BindTools(f.Chat));
        Assert.True((await f.Run()).IsError);
        if (connected) await f.Native.WaitAsync(f.Token);
    }

    [Fact]
    public async Task NativeDisconnectCancelsPendingRequestsAndDisallowsFurtherUse()
    {
        await using var f = new ChromeFixture();
        f.Enable();
        await f.ConnectAsync();
        var task = f.Run();
        await f.CommandAsync();
        await f.Pipe.DisposeAsync();
        await f.Native.WaitAsync(f.Token);
        Assert.True((await task).IsError);
        Assert.Equal(ChromeState.Disconnected, f.Bridge.Status.State);
        Assert.Empty(f.Bridge.BindTools(f.Chat));
        Assert.True((await f.Run()).IsError);
    }

    [Fact]
    public async Task RevocationIsIdempotentAndOldBindingsCannotControlNewShares()
    {
        await using var f = new ChromeFixture();
        f.Enable();
        string code = f.Pairing.Code;
        var binding = f.Binding;
        await f.ConnectAsync();
        var active = f.Run();
        await f.CommandAsync();
        await f.Bridge.DisableAsync();
        await f.Bridge.DisableAsync();
        Assert.True((await active).IsError);
        Assert.Equal(ChromeState.Disabled, f.Bridge.Status.State);
        f.Enable();
        Assert.NotEqual(code, f.Pairing.Code);
        await f.ConnectAsync();
        Assert.True((await binding.Execute(Call("current_surface"), f.Token)).IsError);
        Assert.Equal(ChromeState.Connected, f.Bridge.Status.State);
        await f.Bridge.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => f.Bridge.Enable(f.Chat, new(Origin)));
    }
}