using QwenPaw.Core;

namespace QwenPaw.Acp.Tests;

public sealed class RoundTripTests
{
    [Fact]
    public async Task ReconnectListsAndReplaysOnlySessionsOwnedByThisAgent()
    {
        await using var test = new AgentFixture();
        var privateChat = ChatSpec.Create("main");
        test.Store.SaveChat(privateChat);
        var otherCwd = Path.Combine(test.Root, "subdirectory");
        string id;
        await using (var first = await test.ConnectAsync())
        {
            var client = first.Client;
            Assert.Equal("qwenpaw", client.Capabilities.AgentName);
            Assert.True(client.Capabilities is { LoadSession: true, ListSessions: true, CloseSession: true, ResumeSession: true });
            id = (await client.NewSessionAsync(test.Root, test.Token)).SessionId;
            await client.NewSessionAsync(otherCwd, test.Token);
            var result = await client.PromptAsync(id, "hello", cancellationToken: test.Token);
            Assert.Equal("end_turn", result.StopReason);
            Assert.Equal(16, result.Raw.GetProperty("usage").GetProperty("totalTokens").GetInt32());
            Assert.Equal("acp", test.Store.GetChat(id)!.Source);
            await client.CloseSessionAsync(id, test.Token);
            await Assert.ThrowsAsync<AcpException>(() => client.PromptAsync(id, "closed", cancellationToken: test.Token));
        }

        await using (var second = await test.ConnectAsync())
        {
            var client = second.Client;
            var page = await client.ListSessionsAsync(test.Root, cancellationToken: test.Token);
            var info = Assert.Single(page.Sessions);
            Assert.Equal(id, info.SessionId);
            Assert.Equal("hello", info.Title);
            Assert.Null(page.NextCursor);
            Assert.Equal(2, (await client.ListSessionsAsync(cancellationToken: test.Token)).Sessions.Count);
            var replay = new List<AcpUpdate>();
            await client.LoadSessionAsync(id, test.Root, replay.Add, test.Token);
            Assert.Equal(["user_message_chunk", "agent_message_chunk"], replay.Select(item => item.Kind));
            Assert.Equal(["hello", "echo hello"], replay.Select(item => item.Text));
            await client.CloseSessionAsync(id, test.Token);
            replay.Clear();
            client.SessionUpdated += replay.Add;
            await client.ResumeSessionAsync(id, test.Root, test.Token);
            Assert.Empty(replay);
            await client.PromptAsync(id, "again", cancellationToken: test.Token);
            Assert.Equal(4, test.Store.History(id).Count);
            await Assert.ThrowsAsync<AcpException>(() => client.LoadSessionAsync(privateChat.Id, test.Root,
                cancellationToken: test.Token));
            await Assert.ThrowsAsync<AcpException>(() => client.ResumeSessionAsync(id, otherCwd, test.Token));
        }

        await using var otherAgent = await test.ConnectAsync("other");
        Assert.Empty((await otherAgent.Client.ListSessionsAsync(cancellationToken: test.Token)).Sessions);
        await Assert.ThrowsAsync<AcpException>(() => otherAgent.Client.LoadSessionAsync(id, test.Root, cancellationToken: test.Token));
    }

    [Fact]
    public async Task StreamsBeforeCompletionAndDoesNotRepeatCommittedText()
    {
        await using var test = new AgentFixture();
        await using var link = await test.ConnectAsync();
        var client = link.Client;
        var id = (await client.NewSessionAsync(test.Root, test.Token)).SessionId;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updates = new List<AcpUpdate>();
        var prompt = client.PromptAsync(id, "stream", item =>
        {
            updates.Add(item);
            if (item.Text == "Hello ")
                first.TrySetResult();
        }, cancellationToken: test.Token);
        await first.Task.WaitAsync(test.Token);
        Assert.False(prompt.IsCompleted);
        await Assert.ThrowsAsync<AcpException>(() => client.PromptAsync(id, "overlap", cancellationToken: test.Token));
        test.Loop.Continue.SetResult();
        Assert.Equal("end_turn", (await prompt).StopReason);
        Assert.Equal("Hello world", string.Concat(updates.Where(e => e.Kind == "agent_message_chunk").Select(e => e.Text)));
        Assert.Equal(12, Assert.Single(updates, e => e.Kind == "usage_update").Raw.GetProperty("used").GetInt32());
        Assert.Equal("Hello world", test.Store.History(id)[^1].Text);
        Assert.Equal(RunState.Completed, Assert.Single(test.Store.Runs(id)).State);
    }

    [Theory]
    [InlineData("allow_once", true)]
    [InlineData("reject_once", false)]
    [InlineData("invented_option", false)]
    [InlineData(null, false)]
    public async Task RuntimeApprovalsRequireTheSelectedOfferedOption(string? selection, bool allowed)
    {
        await using var test = new AgentFixture();
        await using var link = await test.ConnectAsync();
        var client = link.Client;
        var id = (await client.NewSessionAsync(test.Root, test.Token)).SessionId;
        AcpPermission? received = null;
        var updates = new List<AcpUpdate>();
        var result = await client.PromptAsync(id, "tool", updates.Add, selection == null ? null : (request, _) =>
        {
            received = request;
            return Task.FromResult<string?>(selection);
        }, test.Token);
        Assert.Equal("end_turn", result.StopReason);
        var start = Assert.Single(updates, x => x.Kind == "tool_call");
        var end = Assert.Single(updates, x => x.Kind == "tool_call_update");
        Assert.Equal(start.ToolCallId, end.ToolCallId);
        Assert.Equal(allowed ? "completed" : "failed", end.Status);
        Assert.Equal(allowed ? 1 : 0, test.Workspace.Invocations);
        Assert.Equal(allowed ? "approved" : "denied", test.Store.History(id)[^1].Text);
        if (selection != null)
        {
            Assert.NotNull(received);
            Assert.Equal(start.ToolCallId, received.ToolCallId);
            Assert.Equal("write_file", received.Title);
            Assert.Equal("edit", received.Kind);
            Assert.Equal("output.md", received.RawInput!.Value.GetProperty("path").GetString());
            Assert.Equal(["allow_once", "reject_once"], received.Options.Select(o => o.Kind));
        }
    }

    [Fact]
    public async Task CanCancelWhileAClientPermissionDialogIsPending()
    {
        await using var test = new AgentFixture();
        await using var link = await test.ConnectAsync();
        var client = link.Client;
        var id = (await client.NewSessionAsync(test.Root, test.Token)).SessionId;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = client.PromptAsync(id, "tool", onPermission: async (_, ct) =>
        {
            asked.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { closed.SetResult(); }
            return "allow_once";
        }, cancellationToken: test.Token);
        await asked.Task.WaitAsync(test.Token);
        await client.CancelAsync(id, test.Token);
        Assert.Equal("cancelled", (await request).StopReason);
        await closed.Task.WaitAsync(test.Token);
        Assert.Equal(0, test.Workspace.Invocations);
        Assert.Equal(RunState.Cancelled, Assert.Single(test.Store.Runs(id)).State);
        Assert.Equal("end_turn", (await client.PromptAsync(id, "next", cancellationToken: test.Token)).StopReason);
    }

    [Fact]
    public async Task CallerCancellationDrainsTheOriginalPromptAndAllowsAnImmediateNextTurn()
    {
        await using var test = new AgentFixture();
        await using var link = await test.ConnectAsync();
        var client = link.Client;
        var id = (await client.NewSessionAsync(test.Root, test.Token)).SessionId;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        var task = client.PromptAsync(id, "wait", item =>
        {
            if (item.Text == "working")
                cancel.Cancel();
        }, cancellationToken: cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.Equal(RunState.Cancelled, Assert.Single(test.Store.Runs(id)).State);
        Assert.Equal("end_turn", (await client.PromptAsync(id, "after", cancellationToken: test.Token)).StopReason);
    }

    [Fact]
    public async Task ConfigurationIsSessionScopedAndCannotBypassPermissions()
    {
        await using var test = new AgentFixture();
        await using var link = await test.ConnectAsync();
        var client = link.Client;
        var first = await client.NewSessionAsync(test.Root, test.Token);
        var second = await client.NewSessionAsync(test.Root, test.Token);
        Assert.Equal("fixture:first", first.CurrentModelId);
        Assert.Contains("alt:second", first.Models);
        await using var other = new Runtime.PawRuntime(test.Root, test.Store, test.Loop, _ => test.Workspace);
        using (other.ReserveIdle(first.SessionId))
            await Assert.ThrowsAsync<AcpException>(() => client.SetModelAsync(first.SessionId, "alt:second", test.Token));
        Assert.Null(test.Store.GetChat(first.SessionId)!.ProviderId);
        await client.SetModelAsync(first.SessionId, "alt:second", test.Token);
        await client.SetConfigAsync(first.SessionId, "mode", "no_tools", test.Token);
        await Assert.ThrowsAsync<AcpException>(() => client.SetConfigAsync(first.SessionId, "mode", "bypassPermissions", test.Token));
        await Assert.ThrowsAsync<AcpException>(() => client.SetModelAsync(first.SessionId, "unregistered:any", test.Token));
        await client.PromptAsync(first.SessionId, "check", cancellationToken: test.Token);
        Assert.Equal("alt", test.Loop.Last!.Provider.Id);
        Assert.Empty(test.Loop.Last.Tools);
        await client.PromptAsync(second.SessionId, "check", cancellationToken: test.Token);
        Assert.Equal("fixture", test.Loop.Last!.Provider.Id);
        Assert.Contains(test.Loop.Last.Tools, tool => tool.Name == "write_file");
    }

    [Fact]
    public async Task AcceptsDeclaredMediaAndEmbeddedResourcesAndReplaysThem()
    {
        await using var test = new AgentFixture();
        await using var link = await test.ConnectAsync();
        var client = link.Client;
        var id = (await client.NewSessionAsync(test.Root, test.Token)).SessionId;
        Attachment[] media = [new("pic.png", "image/png", "AQI="), new("voice.wav", "audio/wav", "AwQ="),
            new("guide.pdf", "application/pdf", "BQY=")];
        await client.PromptWithFilesAsync(id, "files", media, cancellationToken: test.Token);
        Assert.Equal(media.Select(f => f.DataBase64), test.Store.History(id)[0].Attachments!.Select(f => f.DataBase64));
        var replay = new List<AcpUpdate>();
        await client.LoadSessionAsync(id, test.Root, replay.Add, test.Token);
        Assert.Equal(["text", "image", "audio", "resource"], replay.Where(e => e.Kind == "user_message_chunk")
            .Select(e => e.Raw.GetProperty("content").GetProperty("type").GetString()));
        await Assert.ThrowsAsync<AcpException>(() =>
            client.PromptWithFilesAsync(id, "fail", [new("bad", "image/png", "bad")], cancellationToken: test.Token));
        Assert.Single(test.Store.Runs(id));
    }
}
