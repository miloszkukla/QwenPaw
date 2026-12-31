using Xunit;
using static QwenPaw.Chrome.Tests.ChromeFixture;

namespace QwenPaw.Chrome.Tests;

public sealed class ReceiptTests
{
    [Theory]
    [InlineData("wrong-session")]
    [InlineData("wrong-command")]
    [InlineData("wrong-fingerprint")]
    [InlineData("unapproved")]
    [InlineData("duplicate")]
    [InlineData("commit")]
    [InlineData("shape")]
    [InlineData("bounds")]
    [InlineData("opaque")]
    [InlineData("blank")]
    [InlineData("control")]
    [InlineData("credential")]
    [InlineData("one-time-code")]
    [InlineData("oversize")]
    public async Task InvalidApprovalOrResultTerminatesTheShareAndIsNeverForwarded(string issue)
    {
        await using var f = new ChromeFixture();
        f.Enable();
        await f.ConnectAsync();
        string action = issue is "blank" or "control" or "oversize" or "credential" or "one-time-code" ? "read_selection" : "current_surface";
        var task = f.Run(action);
        var request = await f.CommandAsync(action);
        const string privateDetail = "details-must-stay-private";
        switch (issue)
        {
            case "wrong-session":
                await f.ApproveAsync(request, session: "unrelated");
                break;
            case "wrong-command":
                await f.ApproveAsync(request, id: "unrelated");
                break;
            case "wrong-fingerprint":
                await f.ApproveAsync(request, fingerprint: "unrelated");
                break;
            case "unapproved":
                await f.ReceiptAsync(request, new { status = "approved", commitId = "guessed", value = new { text = privateDetail } });
                break;
            default:
                string commit = await f.CommitAsync(request);
                if (issue == "duplicate")
                {
                    await f.ApproveAsync(request);
                    break;
                }
                object value = issue switch
                {
                    "shape" => new { width = 100, height = 100, percent = 15, privateDetail },
                    "bounds" => new { width = 100, height = 100, percent = 101 },
                    "blank" => new { text = "" },
                    "credential" => new { text = "Bearer " + privateDetail },
                    "one-time-code" => new { text = "Your code is 123456" },
                    "control" => new { text = privateDetail + "\n" },
                    "oversize" => new { text = new string('x', 1025) },
                    _ => new { width = 100, height = 100, percent = 15 }
                };
                await f.ReceiptAsync(request,
                    new { status = "approved", commitId = issue == "commit" ? "another" : commit, value },
                    state: issue == "opaque" ? "RUNNING" : "COMPLETED");
                break;
        }
        var result = await task;
        Assert.True(result.IsError);
        Assert.DoesNotContain(privateDetail, result.Text);
        Assert.Equal(ChromeState.Disconnected, f.Bridge.Status.State);
        Assert.Null(f.Bridge.Status.PendingAction);
        Assert.Empty(f.Bridge.BindTools(f.Chat));
        await f.Native.WaitAsync(f.Token);
    }

    [Theory]
    [InlineData("pairing")]
    [InlineData("approval")]
    [InlineData("lifetime")]
    public async Task ExpirationRevokesBothPendingActionsAndFutureBindings(string stage)
    {
        await using var f = new ChromeFixture();
        f.Enable(stage switch
        {
            "pairing" => new(Origin, PairingSeconds: 1),
            "approval" => new(Origin, ActionTimeoutSeconds: 1),
            _ => new(Origin, ShareSeconds: 1)
        });
        if (stage != "pairing")
            await f.ConnectAsync();
        if (stage != "lifetime")
        {
            var task = f.Run();
            if (stage == "approval") await f.CommandAsync();
            Assert.True((await task).IsError);
        }
        await f.UntilAsync(ChromeState.Expired);
        Assert.Null(f.Bridge.Status.PendingAction);
        Assert.Empty(f.Bridge.BindTools(f.Chat));
        Assert.True((await f.Run()).IsError);
    }

    [Fact]
    public async Task ConcurrentSendersCannotShareAnApproval()
    {
        await using var f = new ChromeFixture();
        f.Enable();
        await f.ConnectAsync();
        var tasks = Enumerable.Range(0, 20).Select(_ => f.Run("scroll_down")).ToArray();
        var request = await f.CommandAsync("scroll_down");
        var commit = await f.CommitAsync(request);
        await f.ReceiptAsync(request, new
        {
            status = "approved", commitId = commit, value = new { width = 1200, height = 800, percent = 22 }
        });
        var replies = await Task.WhenAll(tasks);
        Assert.Single(replies, m => !m.IsError);
        Assert.Equal(19, replies.Count(m => m.IsError));
        Assert.Equal(ChromeState.Connected, f.Bridge.Status.State);
    }
}