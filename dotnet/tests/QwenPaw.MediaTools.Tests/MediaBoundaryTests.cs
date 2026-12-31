using QwenPaw.Core;
using QwenPaw.Documents;
using QwenPaw.Workspace;

namespace QwenPaw.MediaTools.Tests;

public sealed class MediaBoundaryTests : MediaFixture
{
    [Theory]
    [InlineData("../out.png")]
    [InlineData("data/../desktop.png")]
    [InlineData(@"..\escape.png")]
    [InlineData(@"\unc\project\photo.png")]
    [InlineData("C:/tmp/file.png")]
    [InlineData("/absolute.png")]
    [InlineData("~/.ssh/id_rsa")]
    [InlineData(".env")]
    [InlineData(".git/config")]
    [InlineData(".qwenpaw/draft.txt")]
    [InlineData("credentials.json")]
    [InlineData("private\u202eexe.png")]
    [InlineData("new\nline.wav")]
    [InlineData("foo.png:stream")]
    [InlineData("https://files.invalid/image.png")]
    [InlineData("http://127.0.0.1/image.png")]
    [InlineData("file:///example.wav")]
    [InlineData("data:image/png;base64,AAAA")]
    [InlineData("invalid\u0000.png")]
    public async Task UnsupportedPathsFailAtReviewAndExecution(string path)
    {
        foreach (var binding in await new MediaToolService(Files, Deliver).BindToolsAsync(Chat, Ct))
        {
            var call = Call(binding.Definition.Name, path);
            Assert.True(binding.Review!(call).Blocked);
            var result = await binding.Execute(call, Ct);
            Assert.True(result.IsError);
            Assert.Null(result.Attachments);
            Assert.DoesNotContain(path, result.Text, StringComparison.Ordinal);
        }
        Assert.Empty(Delivered);
        Assert.Empty(Root.EnumerateFileSystemInfos());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"file_path":null}""")]
    [InlineData("""{"file_path":123}""")]
    [InlineData("""{"file_path":"local.txt","file_path":"other.txt"}""")]
    [InlineData("""{"file_path":"local.txt","\u0066ile_path":"other.txt"}""")]
    [InlineData("""{"file_path":"local.txt","recipient":"other-chat"}""")]
    [InlineData("""{"file_path":"local.txt","user_id":"user2"}""")]
    [InlineData("""{"file_path":"local.txt","channel":"external"}""")]
    [InlineData("""{"file_path":"local.txt","approved":true}""")]
    [InlineData("""{"file_path":["local.txt"]}""")]
    [InlineData("""{"file_path":"\ud800"}""")]
    public async Task DeliveryRejectsMalformedRequestsAndCallerSelectedRecipients(string json)
    {
        await Save("local.txt", "safe local text"u8.ToArray());
        var send = await Tool(Send);
        var call = new ToolCall("test", Send, json);
        Assert.True(send.Review!(call).Blocked);
        var result = await send.Execute(call, Ct);
        Assert.True(result.IsError);
        Assert.Null(result.Attachments);
        Assert.Empty(Delivered);
    }

    [Fact]
    public async Task NoAlternateBindingOrHiddenArgumentCanDeliver()
    {
        var send = await Tool(Send);
        var mismatched = Call(Send, "local.txt") with { Name = Image };
        var oversized = new ToolCall("too-big", Send, new string(' ', 8193));
        foreach (var call in new[] { mismatched, oversized, Call(Send, "local.txt") with { Id = "" } })
        {
            Assert.True(send.Review!(call).Blocked);
            Assert.True((await send.Execute(call, Ct)).IsError);
        }
        Assert.Empty(Delivered);
    }

    [Fact]
    public async Task ReadDisableRulesAndProtectedPathsApplyToAllFourTools()
    {
        await Save("restricted/sample.png", Fixture("png"));
        await Save("other/sample.png", Fixture("png"));
        await Save("legacy/sample.png", Fixture("png"));
        var offline = new WorkspaceService(Root.FullName, false, new(DeniedTools: ["read_file"]));
        Assert.Empty(await new MediaToolService(offline, Deliver).BindToolsAsync(Chat, Ct));
        var guarded = new WorkspaceService(Root.FullName, false, new(ProtectedPaths: ["restricted"],
            DenyRules: [new("deny", "read_file", "file_path", "^other/"),
                new("legacy", "read_file", "file_path", @"^legacy\\")]));
        foreach (var tool in await new MediaToolService(guarded, Deliver).BindToolsAsync(Chat, Ct))
        {
            foreach (string path in new[] { "restricted/sample.png", @"other\sample.png", "other/sample.png", @"legacy\sample.png", "legacy/sample.png" })
            {
                var call = Call(tool.Definition.Name, path);
                Assert.True(tool.Review!(call).Blocked);
                Assert.True((await tool.Execute(call, Ct)).IsError);
            }
        }
        Assert.Empty(Delivered);
    }

    [Fact]
    public async Task SymlinkSubstitutionAfterReviewStillCannotDeliver()
    {
        if (OperatingSystem.IsWindows()) return;
        await Save("visible.txt", "original"u8.ToArray());
        await Save("other.txt", "hidden"u8.ToArray());
        var send = await Tool(Send);
        var call = Call(Send, "visible.txt");
        Assert.False(send.Review!(call).Blocked);
        string visible = Path.Combine(Root.FullName, "visible.txt");
        File.Delete(visible);
        File.CreateSymbolicLink(visible, Path.Combine(Root.FullName, "other.txt"));
        var result = await send.Execute(call, Ct);
        Assert.True(result.IsError);
        Assert.DoesNotContain("hidden", result.Text);
        Assert.Empty(Delivered);
    }

    [Fact]
    public async Task DeliveryRejectsCredentialsInsideStoredTextJsonAndCompressedDocuments()
    {
        await Save("notes.md", "password=offline-sample"u8.ToArray());
        await Save("configdata.json", """{"pass\u0077ord":"offline-sample"}"""u8.ToArray());
        await Save("report.docx", await DocumentService.BuildAsync("report.docx",
            new("Example", "password=offline-sample"), Ct));
        foreach (string path in new[] { "notes.md", "configdata.json", "report.docx" })
        {
            var result = await Invoke(Send, path);
            Assert.True(result.IsError, path);
            Assert.DoesNotContain("offline-sample", result.Text);
            Assert.Null(result.Attachments);
        }
        Assert.Empty(Delivered);
    }

    [Fact]
    public async Task MissingDirectoryUnsupportedAndUnsafeFilesAreNeverDelivered()
    {
        await Save("nested/empty.txt", []);
        await Save("nested/blob.txt", [0, 1, 2, 255]);
        await Save("nested/data.json", "invalid"u8.ToArray());
        await Save("nested/program.exe", "MZ"u8.ToArray());
        await Save("nested/script.js", "alert(1)"u8.ToArray());
        await Save("nested/site.svg", "<svg></svg>"u8.ToArray());
        await Save("nested/index.html", "<html>"u8.ToArray());
        await Save("nested/invoice.pdf", "not a pdf"u8.ToArray());
        foreach (var entry in Root.EnumerateFiles("*", SearchOption.AllDirectories))
            Assert.True((await Invoke(Send, "nested/" + entry.Name)).IsError, entry.Name);
        Assert.True((await Invoke(Send, "missing.txt")).IsError);
        Assert.True((await Invoke(Send, "nested")).IsError);
        Assert.Empty(Delivered);
    }

    [Fact]
    public async Task InvalidAndProtectedTranscriptsOrCallbackErrorsNeverReachTheModel()
    {
        await Save("input.wav", Fixture("wav"));
        foreach (string response in new[] { "", "password=offline-sample", "bad\u0000control", new string('x', 12001) })
        {
            var service = new MediaToolService(Files, transcribe: (_, _, _) => Task.FromResult(response));
            var result = await Invoke(Audio, "input.wav", service);
            Assert.True(result.IsError);
            Assert.DoesNotContain("offline-sample", result.Text);
            Assert.Null(result.Attachments);
        }
        var failing = new MediaToolService(Files, (_, _, _) => throw new IOException("private internal reason"),
            (_, _, _) => throw new IOException("private internal reason"));
        foreach (string name in new[] { Audio, Send })
        {
            var result = await Invoke(name, "input.wav", failing);
            Assert.True(result.IsError);
            Assert.DoesNotContain("private internal reason", result.Text);
            Assert.Null(result.Attachments);
        }
    }

    [Fact]
    public async Task CancellationBeforeReadAndDuringCallbackPropagates()
    {
        await Save("notes.txt", "example"u8.ToArray());
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new MediaToolService(Files, async (_, _, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
        });
        var binding = await Tool(Send, service);
        var running = binding.Execute(Call(Send, "notes.txt"), cancel.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.BindToolsAsync(Chat, cancel.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => binding.Execute(Call(Send, "notes.txt"), cancel.Token));
        Assert.Empty(Delivered);
    }
}
