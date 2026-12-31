using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Mailbox.Tests;

public sealed class ToolTests
{
    [Theory]
    [InlineData("gmail.com", "gmail.com", false)]
    [InlineData("qq.com", "qq.com", true)]
    [InlineData("foxmail.com", "qq.com", true)]
    [InlineData("sina.com", "sina.com", false)]
    [InlineData("sina.cn", "sina.cn", false)]
    [InlineData("aliyun.com", "aliyun.com", false)]
    [InlineData("163.com", "163.com", true)]
    [InlineData("126.com", "126.com", true)]
    [InlineData("yeah.net", "yeah.net", true)]
    public void PersonalEndpointsAreFixedByDomain(string domain, string host, bool identify)
    {
        var provider = MailProvider.ForAddress("test@" + domain);
        Assert.Equal("imap." + host, provider.ImapHost);
        Assert.Equal("smtp." + host, provider.SmtpHost);
        Assert.Equal(identify, provider.Identify);
        Assert.Equal(993, MailProvider.ImapPort);
        Assert.Equal(465, MailProvider.SmtpPort);
    }

    [Theory]
    [InlineData("other@example.org")]
    [InlineData("me@custom.gmail.com")]
    [InlineData("test@exmail.qq.com")]
    [InlineData("test@outlook.com")]
    [InlineData("user@gmail.com\r\nX-Header: abuse")]
    [InlineData("Name <user@gmail.com>")]
    [InlineData("first@qq.com,second@qq.com")]
    public void RejectsUnknownProvidersAndAmbiguousAccountIdentities(string address) =>
        Assert.Throws<ArgumentException>(() => MailProvider.ForAddress(address));

    [Fact]
    public async Task OptInBindingsAreApprovalGatedAndExposeNeitherCredentialsNorStateManagement()
    {
        Assert.Empty(MailboxTools.Create());
        await using var test = new MailFixture();
        Assert.Equal(20, test.Service.Tools.Count);
        Assert.Equal(20, test.Service.Tools.Select(t => t.Definition.Name).Distinct().Count());
        foreach (var binding in test.Service.Tools)
        {
            var definition = binding.Definition;
            Assert.True(definition.RequiresApproval);
            Assert.DoesNotContain("credential", definition.Name);
            Assert.DoesNotContain(MailFixture.Variable, definition.Schema);
            var schema = JsonElement.Parse(definition.Schema);
            Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
            Assert.False(schema.GetProperty("properties").TryGetProperty("password", out _));
            var response = await binding.Execute(new ToolCall("not-the-call", "unrelated", "{}"), test.Token);
            Assert.True(response.IsError);
        }
        Assert.Empty(test.Commands);
        Assert.Throws<ArgumentException>(() => new MailboxService(test.Options with { CredentialVariable = "a=secret" }));
        Assert.Throws<ArgumentException>(() => new MailboxService(test.Options with { StateDirectory = "local" }));
        Assert.Throws<ArgumentException>(() =>
            new MailboxService(test.Options with { StateDirectory = test.Workspace.Root }, test.Workspace));
    }

    [Theory]
    [InlineData("list_messages", """{"limit":101}""")]
    [InlineData("list_messages", """{"offset":-1}""")]
    [InlineData("get_message", """{"uid":"1:*","folder":"INBOX"}""")]
    [InlineData("get_message", """{"uid":"1","uid":"2","folder":"INBOX"}""")]
    [InlineData("get_message", """{"uid":0,"folder":"INBOX"}""")]
    [InlineData("check_auth", """{"credential":"secret"}""")]
    [InlineData("check_auth", """{"imap_host":"localhost"}""")]
    [InlineData("delete_message", """{"uid":1,"folder":"INBOX"}""")]
    [InlineData("send_message", """{"to":[],"subject":"hi","body":"yes"}""")]
    [InlineData("send_message", """{"to":["a@example.org"],"subject":"hi\nCc: bad@example.org","body":"text"}""")]
    [InlineData("send_message", """{"to":["address <a@example.org>"],"subject":"hi","body":"text"}""")]
    [InlineData("search_messages", """{"since":"bad-date"}""")]
    [InlineData("get_mailbox_stats", """{"days":366}""")]
    public async Task InvalidCallsReturnErrorsWithoutConnecting(string name, string args)
    {
        await using var test = new MailFixture();
        var result = await test.CallAsync(name, args);
        Assert.True(result.IsError);
        Assert.False(test.Connected.Task.IsCompleted);
    }

    [Fact]
    public async Task RegistrationGuidanceRunsOfflineAndCannotSetCredentials()
    {
        await using var test = new MailFixture();
        var netease = await test.RunAsync("create_mailbox", new { domain = "163.com", username = "agent_9" });
        Assert.Equal("agent_9", netease.GetProperty("username").GetString());
        var qq = await test.RunAsync("create_mailbox", new { domain = "foxmail.com" });
        Assert.Matches("^[a-z][a-z0-9]{9}$", qq.GetProperty("username").GetString());
        Assert.True((await test.CallAsync("create_mailbox", new { domain = "gmail.com" })).IsError);
        Assert.True((await test.CallAsync("create_mailbox", new { domain = "qq.com", username = "1" })).IsError);
        Assert.False(test.Connected.Task.IsCompleted);
    }

    [Fact]
    public async Task CredentialIsResolvedForEachCallAndServerErrorsAreRedacted()
    {
        await using var test = new MailFixture("foxmail.com") { Password = null };
        Assert.True((await test.CallAsync("check_auth")).IsError);
        Assert.False(test.Connected.Task.IsCompleted);
        test.Password = MailFixture.Credential;
        test.RejectSmtp = true;
        var check = await test.RunAsync("check_auth");
        Assert.True(check.GetProperty("imap_ok").GetBoolean());
        Assert.False(check.GetProperty("smtp_ok").GetBoolean());
        Assert.Contains(test.Commands, c => c.StartsWith("ID "));
        var result = await test.CallAsync("send_message", new { to = "a@example.org", subject = "Hi", body = "private" });
        Assert.True(result.IsError);
        Assert.DoesNotContain("private", result.Text);
        Assert.Empty(test.Sent);
    }

    [Fact]
    public async Task CallerCancellationStopsAStalledProtocolRead()
    {
        await using var test = new MailFixture { Stall = true };
        using var stop = new CancellationTokenSource();
        var call = test.CallAsync("list_folders", token: stop.Token);
        await test.Connected.Task.WaitAsync(test.Token);
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
