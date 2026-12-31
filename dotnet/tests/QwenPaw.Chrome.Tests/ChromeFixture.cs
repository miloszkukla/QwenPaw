using System.IO.Pipes;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using Xunit;

namespace QwenPaw.Chrome.Tests;

internal sealed class ChromeFixture : IAsyncDisposable
{
    internal const string Origin = "https://docs.example.org";
    internal const int Tab = 17;
    internal const string DocumentId = "15C3AB3F46CC4830996C173C9135EEC9";
    internal readonly ChromeBridge Bridge = new();
    internal readonly ChatSpec Chat = ChatSpec.Create("main");
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
    private readonly List<(NamedPipeServerStream Extension, NamedPipeClientStream Host, Task<int> Worker)> _connections = [];
    internal CancellationToken Token => _deadline.Token;
    internal ChromePairing Pairing { get; private set; } = null!;
    internal ToolBinding Binding { get; private set; } = null!;
    internal string Session { get; private set; } = "";
    internal NamedPipeServerStream Pipe => _connections[^1].Extension;
    internal Task<int> Native => _connections[^1].Worker;

    internal void Enable(ChromeOptions? options = null)
    {
        Pairing = Bridge.Enable(Chat, options ?? new(Origin));
        Binding = Assert.Single(Bridge.BindTools(Chat));
    }

    internal static ToolCall Call(string action) =>
        new(Guid.NewGuid().ToString("N"), "chrome_tab", JsonSerializer.Serialize(new { action }));

    internal Task<ChatMessage> Run(string action = "current_surface", CancellationToken? token = null) =>
        Binding.Execute(Call(action), token ?? Token);

    internal async Task StartNativeAsync(string caller = ChromePackage.ExtensionOrigin)
    {
        var name = "qpc-fixture-" + Guid.NewGuid().ToString("N");
        var extension = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var host = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(extension.WaitForConnectionAsync(Token), host.ConnectAsync(Token));
        var worker = ChromeNativeHost.RunAsync(caller, host, host, Token);
        _connections.Add((extension, host, worker));
    }

    internal Task HelloAsync(string? code = null, string origin = Origin, int tab = Tab, int version = 2,
        string document = DocumentId, string extension = ChromePackage.ExtensionId) =>
        WriteAsync(new
        {
            type = "hello", protocolVersion = version, entryId = extension,
            origin, tabId = tab, documentId = document, code = code ?? Pairing.Code
        });

    internal async Task ConnectAsync()
    {
        await StartNativeAsync();
        await HelloAsync();
        var ack = await ReadAsync();
        Assert.Equal("hello_ack", ack.Text("type"));
        Assert.Equal("ok", ack.Text("status"));
        Assert.Equal(ChromePackage.ExtensionId, ack.Text("entryId"));
        Assert.Equal(2, ack.Number("protocolVersion"));
        Assert.Equal(Tab, ack.Number("tabId"));
        Assert.Equal(Origin, ack.Text("origin"));
        Assert.Equal(DocumentId, ack.Text("documentId"));
        Assert.DoesNotContain(Pairing.Code, ack.ToString());
        Session = ack.Text("sessionId");
    }

    internal Task<JsonElement> ReadAsync() => ChromeWire.ReadAsync(Pipe, Token);
    internal Task WriteAsync(object message) => ChromeWire.WriteAsync(Pipe, message, Token);

    internal async Task<JsonElement> CommandAsync(string action = "current_surface")
    {
        var frame = await ReadAsync();
        Assert.Equal("2.0", frame.Text("jsonrpc"));
        Assert.Equal("command.execute", frame.Text("method"));
        var args = frame.Get("params");
        Assert.Equal(frame.Text("id"), args.Text("commandId"));
        Assert.Equal(Session, args.Text("sessionId"));
        Assert.Equal(64, args.Text("commandFingerprint").Length);
        Assert.Equal("VISIBLE", args.Text("commandType"));
        var payload = args.Get("payload");
        Assert.Equal(Tab, payload.Number("tabId"));
        Assert.Equal(Origin, payload.Text("origin"));
        Assert.Equal(DocumentId, payload.Text("documentId"));
        Assert.Equal(action, payload.Text("action"));
        Assert.DoesNotContain(Pairing.Code, frame.ToString());
        Assert.DoesNotContain(Chat.Id, frame.ToString());
        return args;
    }

    internal Task ApproveAsync(JsonElement args, string? session = null, string? id = null, string? fingerprint = null) =>
        WriteAsync(new
        {
            jsonrpc = "2.0", id = id ?? args.Text("commandId"), method = "command.approve",
            @params = new
            {
                sessionId = session ?? Session, commandId = args.Text("commandId"),
                commandFingerprint = fingerprint ?? args.Text("commandFingerprint")
            }
        });

    internal async Task<string> CommitAsync(JsonElement args)
    {
        await ApproveAsync(args);
        var frame = await ReadAsync();
        Assert.Equal("command.commit", frame.Text("method"));
        Assert.Equal(args.Text("commandId"), frame.Text("id"));
        var commit = frame.Get("params");
        Assert.Equal(args.Text("commandFingerprint"), commit.Text("commandFingerprint"));
        Assert.Equal(Session, commit.Text("sessionId"));
        return commit.Text("commitId");
    }

    internal Task ReceiptAsync(JsonElement args, object result, string state = "COMPLETED") => WriteAsync(new
    {
        jsonrpc = "2.0", id = args.Text("commandId"),
        result = new
        {
            receipt = new
            {
                sessionId = Session, commandId = args.Text("commandId"),
                commandFingerprint = args.Text("commandFingerprint"), state, result
            }
        }
    });

    internal async Task UntilAsync(ChromeState state)
    {
        while (Bridge.Status.State != state)
            await Task.Delay(10, Token);
    }

    public async ValueTask DisposeAsync()
    {
        await Bridge.DisposeAsync();
        await _deadline.CancelAsync();
        foreach (var (extension, host, worker) in _connections)
        {
            await extension.DisposeAsync();
            await host.DisposeAsync();
            await worker;
        }
        _deadline.Dispose();
    }
}