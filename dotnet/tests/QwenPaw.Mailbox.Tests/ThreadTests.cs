namespace QwenPaw.Mailbox.Tests;

public sealed class ThreadTests
{
    [Fact]
    public async Task DiscoversPersonalFoldersCreatesNewOnesAndReusesExistingNames()
    {
        await using var test = new MailFixture();
        var result = await test.RunAsync("list_folders");
        Assert.Contains(result.GetProperty("folders").EnumerateArray(), f => f.GetProperty("name").GetString() == "Archive");
        await test.RunAsync("create_folder", new { name = "Archive" });
        Assert.DoesNotContain(test.Commands, c => c.StartsWith("CREATE"));
        var created = await test.RunAsync("create_folder", new { name = "Receipts" });
        Assert.True(created.GetProperty("exists").GetBoolean());
        Assert.Contains(test.Commands, c => c.StartsWith("CREATE") && c.Contains("Receipts"));
    }

    [Fact]
    public async Task SearchesNativeTextAndFallsBackToLocalEnvelopesForRestrictedProviders()
    {
        await using var gmail = new MailFixture();
        var args = new { keyword = "budget", from_address = "amy@example.org", since = "2026-01-01", before = "2026-12-01" };
        var found = await gmail.RunAsync("search_messages", args);
        Assert.Single(found.GetProperty("messages").EnumerateArray());
        var query = Assert.Single(gmail.Commands, c => c.StartsWith("UID SEARCH"));
        Assert.Contains("TEXT", query);
        Assert.Contains("FROM", query);
        Assert.Contains("SINCE", query);
        Assert.Contains("BEFORE", query);
        await using var netease = new MailFixture("163.com");
        var local = await netease.RunAsync("search_messages", args);
        Assert.Single(local.GetProperty("messages").EnumerateArray());
        Assert.True(local.GetProperty("local_envelope_filter").GetBoolean());
        var limited = Assert.Single(netease.Commands, c => c.StartsWith("UID SEARCH"));
        Assert.DoesNotContain("TEXT", limited);
        Assert.DoesNotContain("FROM", limited);
        var absent = await netease.RunAsync("search_messages", new { keyword = "unrelated" });
        Assert.Empty(absent.GetProperty("messages").EnumerateArray());
    }

    [Fact]
    public async Task IncrementalThreadSyncPersistsLabelsAndReloadsEnvelopesOnUidValidityChange()
    {
        await using var test = new MailFixture();
        var page = await test.RunAsync("list_threads");
        var thread = Assert.Single(page.GetProperty("threads").EnumerateArray());
        string id = thread.GetProperty("thread_id").GetString()!;
        Assert.Equal(2, thread.GetProperty("message_count").GetInt32());
        Assert.Equal(1, thread.GetProperty("unread_count").GetInt32());
        Assert.Equal(2, test.Commands.Count(c => c.Contains("ENVELOPE")));
        var details = await test.RunAsync("get_thread", new { thread_id = id });
        Assert.Equal("INBOX", details.GetProperty("messages")[0].GetProperty("folder").GetString());
        Assert.Equal("Sent", details.GetProperty("messages")[1].GetProperty("folder").GetString());
        Assert.Equal(2, test.Commands.Count(c => c.Contains("ENVELOPE")));
        await test.RunAsync("update_thread", new { thread_id = id, add_labels = new[] { "Finance" } });
        var filter = await test.RunAsync("list_threads", new { labels = new[] { "finance", "sent" } });
        Assert.Single(filter.GetProperty("threads").EnumerateArray());
        var bad = await test.CallAsync("update_thread", new { thread_id = id, remove_labels = "Sent" });
        Assert.True(bad.IsError);
        test.UidValidity = 9;
        var refreshed = await test.RunAsync("get_thread", new { thread_id = id });
        Assert.Equal(9u, refreshed.GetProperty("messages")[0].GetProperty("uidvalidity").GetUInt32());
        Assert.Equal(4, test.Commands.Count(c => c.Contains("ENVELOPE")));
        var search = await test.RunAsync("search_threads", new { keyword = "Budget" });
        Assert.Equal(id, Assert.Single(search.GetProperty("threads").EnumerateArray()).GetProperty("thread_id").GetString());
    }

    [Fact]
    public async Task StatisticsCountOnlyMessagesInEachFolderAndMatchRepliesByMessageId()
    {
        await using var test = new MailFixture();
        var stats = await test.RunAsync("get_mailbox_stats", new { days = 180 });
        Assert.Equal(1, stats.GetProperty("total_received").GetInt32());
        Assert.Equal(1, stats.GetProperty("total_sent").GetInt32());
        Assert.Equal(2, stats.GetProperty("mean_response_hours").GetDouble());
        Assert.Equal(2, stats.GetProperty("median_response_hours").GetDouble());
        Assert.Equal(0, stats.GetProperty("pending_reply_count").GetInt32());
        Assert.Equal("amy@example.org", stats.GetProperty("top_senders")[0].GetProperty("address").GetString());
    }

    [Fact]
    public async Task TrashOnlyMovesTheReviewedMembership()
    {
        await using var test = new MailFixture();
        var page = await test.RunAsync("list_threads");
        string id = page.GetProperty("threads")[0].GetProperty("thread_id").GetString()!;
        test.Uid++;
        var changed = await test.CallAsync("delete_thread", new { thread_id = id });
        Assert.True(changed.IsError);
        Assert.True((await test.CallAsync("delete_thread", new { thread_id = id })).IsError);
        Assert.DoesNotContain(test.Commands, c => c.StartsWith("UID MOVE"));
        await test.RunAsync("get_thread", new { thread_id = id });
        var result = await test.RunAsync("delete_thread", new { thread_id = id });
        Assert.Equal(2, result.GetProperty("moved").GetInt32());
        Assert.Equal(2, test.Commands.Count(c => c.StartsWith("UID MOVE") && c.Contains("Trash")));
        Assert.DoesNotContain(test.Commands, c => c.Contains("EXPUNGE"));
    }
}
