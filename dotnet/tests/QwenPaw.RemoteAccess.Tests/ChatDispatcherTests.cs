using System.Text;
using System.Text.Json;

namespace QwenPaw.RemoteAccess.Tests;

public sealed class ChatDispatcherTests
{
    private static readonly Guid Node = Guid.Parse("aabbccdd-eefe-4afe-bcab-0123456789ab");
    private static readonly string RelayRun = $"{Node:D}.{new string('a', 64)}.{new string('0', 32)}";

    private static RemoteChatRequest? Parse(byte[] bytes) =>
        ChatDispatcher.Parse(bytes, "request", Node, "account", "profile");

    private static RemoteChatRequest? Envelope(object request) => Parse(JsonSerializer.SerializeToUtf8Bytes(request));
    private static string Body(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    private static RemoteChatRequest? Send(string json) =>
        Envelope(new { method = "POST", path = "/console/chat", body = Body(json) });

    [Theory]
    [InlineData("/chats", "", RemoteChatOperation.ListChats, null)]
    [InlineData("/chats/chat-1", "", RemoteChatOperation.ReadChat, "chat-1")]
    [InlineData("/chats/chat-1", "full_history=false", RemoteChatOperation.ReadChat, "chat-1")]
    [InlineData("/chats/chat-1/status", "", RemoteChatOperation.ReadStatus, "chat-1")]
    [InlineData("/chats/chat-1/messages", "", RemoteChatOperation.ReadMessages, "chat-1")]
    public void ReadOperationsPreserveTheTrustedBinding(string path, string query,
        RemoteChatOperation operation, string? chatId)
    {
        var result = Envelope(new { method = "GET", path, query, headers = new { accept = "application/json" }, body = "" });
        Assert.Equal(new RemoteChatRequest("profile", "account", Node, "request", "default", operation, chatId), result);
    }

    [Theory]
    [InlineData("limit=1&before=42:0", 1, "42:0")]
    [InlineData("before_message_id=msg.2&limit=100", 100, "msg.2")]
    [InlineData("before=msg.1", null, "msg.1")]
    [InlineData("limit=10", 10, null)]
    public void PageHasOnlyTheRequestedCursorAndLimit(string query, int? limit, string? before)
    {
        var result = Envelope(new { method = "GET", path = "/chats/c/messages", agent_id = "work-2", query });
        Assert.Equal(new RemoteChatRequest("profile", "account", Node, "request", "work-2",
            RemoteChatOperation.ReadMessages, "c", Limit: limit, Before: before), result);
    }

    [Fact]
    public void StopAlwaysTargetsOneChatAndItsExactCurrentRun()
    {
        var result = Envelope(new
        {
            method = "POST", path = "/console/chat/stop", query = "expected_run_id=run-1&chat_id=c"
        });
        Assert.Equal(new RemoteChatRequest("profile", "account", Node, "request", "default",
            RemoteChatOperation.StopRun, "c", ExpectedRunId: "run-1"), result);
    }

    [Fact]
    public void SendAcceptsExactlyOneUserTextPartAndANodeBoundRelayIdentity()
    {
        const string text = "  hello / world\n你好 🚀  ";
        var body = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        {
            expected_chat_id = "c",
            input = new[] { new { role = "user", content = new[] { new { type = "text", text } } } }
        }));
        var result = Envelope(new
        {
            method = "POST", path = "/console/chat", agent_id = "assistant",
            query = "", body, run_id = RelayRun,
            headers = new Dictionary<string, string>
            {
                ["content-type"] = "application/json; charset=utf-8", ["accept"] = "text/event-stream"
            }
        });
        Assert.Equal(new RemoteChatRequest("profile", "account", Node, "request", "assistant",
            RemoteChatOperation.SendText, "c", text, RelayRunId: RelayRun), result);
    }

    [Fact]
    public void ConsoleStringAndUserContentHaveTheSameMeaning()
    {
        var plain = Send("""{"chat_id":"c","input":"hello"}""");
        var user = Send("""{"expected_chat_id":"c","input":[{"role":"user","content":"hello"}]}""");
        Assert.Equal(new RemoteChatRequest("profile", "account", Node, "request", "default",
            RemoteChatOperation.SendText, "c", "hello"), plain);
        Assert.Equal(plain, user);
    }

    [Theory]
    [InlineData("GET", "/api/chats", "")]
    [InlineData("GET", "/agents/a/chats", "")]
    [InlineData("GET", "/chats/resolve", "")]
    [InlineData("GET", "/chats/groups", "")]
    [InlineData("GET", "/chats/", "")]
    [InlineData("GET", "/chats/c/", "")]
    [InlineData("GET", "/chats/..", "")]
    [InlineData("GET", "/chats/%2e%2e", "")]
    [InlineData("GET", "/chats/a%252fb", "")]
    [InlineData("GET", "/chats/a\\b", "")]
    [InlineData("GET", "/chats/c?user_id=b", "")]
    [InlineData("GET", "//host/chats", "")]
    [InlineData("GET", "/config", "")]
    [InlineData("GET", "/tools", "")]
    [InlineData("GET", "/chats/c/runs", "")]
    [InlineData("GET", "/chats", "agent_id=someone")]
    [InlineData("GET", "/chats/c", "full_history=true")]
    [InlineData("GET", "/chats/c/status", "user_id=admin")]
    [InlineData("POST", "/approval", "")]
    [InlineData("POST", "/console/chat/command/parse", "")]
    [InlineData("POST", "/console/chat/stop", "chat_id=c")]
    [InlineData("POST", "/console/chat/stop", "expected_run_id=r")]
    [InlineData("POST", "/console/chat/stop", "chat_id=c&expected_run_id=")]
    [InlineData("POST", "/console/chat/stop", "chat_id=x&chat_id=c&expected_run_id=r")]
    [InlineData("POST", "/console/chat/stop", "chat_id=c&expected_run_id=r&force=true")]
    [InlineData("POST", "/console/chat/stop", "chat_id=c&expected_run_id=*")]
    [InlineData("DELETE", "/chats/c", "")]
    [InlineData("get", "/chats", "")]
    public void UnknownOrAmbiguousOperationsAreRejected(string method, string path, string query) =>
        Assert.Null(Envelope(new { method, path, query }));

    [Theory]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    [InlineData("limit=01")]
    [InlineData("limit=+1")]
    [InlineData("limit=1.0")]
    [InlineData("limit=5&limit=6")]
    [InlineData("limit=1&")]
    [InlineData("before=1&before_message_id=2")]
    [InlineData("before=")]
    [InlineData("before=a+b")]
    [InlineData("before=a%26b")]
    [InlineData("before=a=b")]
    [InlineData("before=foo;agent_id=bad")]
    [InlineData("after_message_id=x")]
    public void InvalidPaginationDoesNotFallBackToDefaults(string query) =>
        Assert.Null(Envelope(new { method = "GET", path = "/chats/c/messages", query }));

    [Fact]
    public void SpoofedIdentityMalformedTypesAndDuplicateFieldsAreRejected()
    {
        foreach (var addition in new[]
        {
            """ "request_id":"other" """, """ "node_id":"other" """, """ "account_id":"other" """,
            """ "profile_id":"other" """, """ "agent_id":null """, """ "agent_id":".." """,
            """ "agent_id":"agent/a" """, """ "path":"/chats" """, """ "pa\u0074h":"/chats" """,
            """ "method":"GET" """, """ "agent_id":"x","agent_id":"y" """, """ "query":{} """,
            """ "headers":null """, """ "body":[] """, """ "run_id":null """, """ "body":"e30=" """,
            """ "headers":{"authorization":"local"} """, """ "headers":{"x-agent-id":"other"} """,
            """ "headers":{"x-chat-id":"c"} """, """ "headers":{"x-session-project-dir":"/"} """,
            """ "headers":{"accept":"*/*","accept":"application/json"} """,
            """ "headers":{"accept":"*/*\r\nx-user:admin"} """, """ "headers":{"content-type":3} """,
            """ "headers":{"content-type":"multipart/form-data"} """, """ "headers":{"accept":"text/event-stream"} """
        })
            Assert.Null(Parse(Encoding.UTF8.GetBytes("""{"method":"GET","path":"/chats",""" + addition + "}")));
    }

    [Fact]
    public void OnlyTheEnrolledNodeMaySupplyARelayRunAndOnlyForSend()
    {
        foreach (var run_id in new[]
        {
            RelayRun.Replace(Node.ToString("D"), Guid.NewGuid().ToString("D")),
            RelayRun.ToUpperInvariant(), RelayRun[..^1], RelayRun + "0", RelayRun[..^1] + "z",
            RelayRun.Replace('.', ':'), RelayRun + "\n"
        })
            Assert.Null(Envelope(new
            {
                method = "POST", path = "/console/chat", body = Body("""{"chat_id":"c","input":"hello"}"""), run_id
            }));
        Assert.Null(Envelope(new { method = "GET", path = "/chats", run_id = RelayRun }));
        Assert.Null(Envelope(new
        {
            method = "POST", path = "/console/chat/stop", query = "chat_id=c&expected_run_id=r", run_id = RelayRun
        }));
    }

    [Fact]
    public void NoSessionCreationControlCommandsOverridesOrOtherContent()
    {
        foreach (var json in new[]
        {
            """{"input":"new session"}""", """{"chat_id":"","input":"hello"}""",
            """{"chat_id":"x","expected_chat_id":"y","input":"hello"}""",
            """{"chat_id":"c","input":"x","input":"y"}""", """{"chat_id":"c","input":42}""",
            """{"chat_id":"c","input":"   "}""", """{"chat_id":"c","input":"\t\n /stop"}""",
            """{"chat_id":"c","input":"\u002fapprove"}""", """{"chat_id":"c","input":"a\u0000b"}""",
            """{"chat_id":"c","input":[{"role":"assistant","content":"hi"}]}""",
            """{"chat_id":"c","input":[{"role":"user","role":"user","content":"hi"}]}""",
            """{"chat_id":"c","input":[{"content":"hi"}]}""",
            """{"chat_id":"c","input":[{"role":"user","content":"hi","tools":[]}]}""",
            """{"chat_id":"c","input":[{"role":"user","content":"a"},{"role":"user","content":"b"}]}""",
            """{"chat_id":"c","input":[{"role":"user","content":[{"type":"file","text":"x"}]}]}""",
            """{"chat_id":"c","input":[{"role":"user","content":[{"type":"text","text":"x","url":"f"}]}]}""",
            """{"chat_id":"c","input":[{"role":"user","content":[{"type":"text","text":"x","text":"y"}]}]}""",
            """{"chat_id":"c","input":[{"role":"user","content":[{"type":"text","text":"x"},{"type":"text","text":"y"}]}]}"""
        })
            Assert.Null(Send(json));

        foreach (string key in new[]
        {
            "user_id", "session_id", "channel", "agent_id", "attachments", "config", "command", "tools",
            "approval_level", "provider", "model", "prompt", "expected_run_id", "reconnect"
        })
            Assert.Null(Send(JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["chat_id"] = "c", ["input"] = "hello", [key] = "override"
            })));
    }

    [Fact]
    public void RejectsNonCanonicalBase64InvalidUnicodeAndOversizedPayloadsWithoutThrowing()
    {
        string encoded = Body("""{"chat_id":"c","input":"Hi"}""");
        Assert.EndsWith("fQ==", encoded);
        foreach (string body in new[] { encoded + "\r\n  ", "!!!!", "", encoded[..^3] + "R==", encoded.TrimEnd('=') })
            Assert.Null(Envelope(new { method = "POST", path = "/console/chat", body }));
        Assert.Null(Send("""{"chat_id":"c","input":"\ud800"}"""));
        Assert.Null(Parse([0xff]));
        Assert.Null(Parse([.. """{"method":"GET","path":"/chats/"""u8, 0xff, (byte)'"', (byte)'}']));
        Assert.Null(Parse(new byte[256 * 1024 + 1]));
        Assert.Null(Send(JsonSerializer.Serialize(new { chat_id = "c", input = new string('x', 32769) })));
    }
}
