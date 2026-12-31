using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Workspace;

namespace QwenPaw.Mailbox.Tests;

/// <summary>Scripted IMAP and SMTP peers running only on private, one-use named pipes.</summary>
internal sealed partial class MailFixture : IAsyncDisposable
{
    internal const string Credential = "fixture-secret";
    internal const string Variable = "FIXTURE_MAIL_KEY";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("paw-mail-test-");
    private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(30));
    private readonly List<Task> _connections = [];
    internal readonly ConcurrentQueue<string> Commands = new();
    internal readonly List<string> Sent = [];
    internal CancellationToken Token => _stop.Token;
    internal MailboxOptions Options { get; }
    internal MailboxService Service { get; }
    internal WorkspaceService Workspace { get; }
    internal string? Password { get; set; } = Credential;
    internal uint Uid { get; set; } = 41;
    internal uint UidValidity { get; set; } = 7;
    internal bool Empty { get; set; }
    internal bool RejectSmtp { get; set; }
    internal bool RejectCopy { get; set; }
    internal bool Stall { get; set; }
    internal bool DisconnectOnce { get; set; }
    internal bool Move { get; set; } = true;
    internal bool UidPlus { get; set; } = true;
    internal bool Idling { get; set; }
    internal string ReplyTo { get; set; } = "amy@example.org";
    internal string Authentication { get; set; } = "dmarc=pass header.from=example.org";
    internal TaskCompletionSource Connected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal MailFixture(string domain = "gmail.com", bool accessControl = true)
    {
        Options = new("fixture@" + domain, Variable, Path.Combine(_root.FullName, "private"), accessControl,
            TimeoutSeconds: 10);
        Workspace = new WorkspaceService(Path.Combine(_root.FullName, "workspace"));
        Service = Reopen();
    }

    internal MailboxService Reopen() => new(Options, Workspace, name => name == Variable ? Password : null, ConnectAsync);

    internal async Task<ChatMessage> CallAsync(string name, object? arguments = null, CancellationToken token = default)
    {
        var binding = Service.Tools.Single(t => t.Definition.Name == name);
        var call = new ToolCall("test-id", name, arguments is string raw ? raw : JsonSerializer.Serialize(arguments ?? new { }));
        var result = await binding.Execute(call, token.CanBeCanceled ? token : Token);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal(name, result.ToolName);
        Assert.Equal(call.Id, result.ToolCallId);
        Assert.DoesNotContain(Credential, result.Text);
        return result;
    }

    internal async Task<JsonElement> RunAsync(string name, object? arguments = null)
    {
        var result = await CallAsync(name, arguments);
        Assert.False(result.IsError, result.Text + "\n" + string.Join('\n', Commands));
        return JsonElement.Parse(result.Text);
    }

    private async Task<Stream> ConnectAsync(bool smtp, CancellationToken token)
    {
        if (DisconnectOnce)
        {
            DisconnectOnce = false;
            throw new IOException("Synthetic transient disconnect");
        }
        var name = "qwenpaw-mail-" + Guid.NewGuid().ToString("N");
        var peer = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        await Task.WhenAll(peer.WaitForConnectionAsync(token), client.ConnectAsync(token));
        _connections.Add(ServeAsync(peer, smtp));
        return client;
    }

    private async Task ServeAsync(NamedPipeServerStream pipe, bool smtp)
    {
        try
        {
            await using var owned = pipe;
            Connected.TrySetResult();
            if (Stall)
                await Task.Delay(Timeout.Infinite, Token);
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true)
            {
                AutoFlush = true, NewLine = "\r\n"
            };
            if (smtp)
                await SmtpAsync(reader, writer);
            else
                await ImapAsync(reader, writer);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (IOException) when (!pipe.IsConnected || _stop.IsCancellationRequested) { }
    }

    private async Task SmtpAsync(StreamReader reader, StreamWriter writer)
    {
        await writer.WriteLineAsync("220 fixture.invalid ESMTP");
        while (await reader.ReadLineAsync(Token) is { } line)
        {
            string verb = line.Split(' ')[0];
            Commands.Enqueue(verb == "AUTH" ? "AUTH" : line);
            if (verb is "EHLO" or "HELO")
                await writer.WriteLineAsync("250-fixture.invalid\r\n250-AUTH PLAIN\r\n250 8BITMIME");
            else if (verb == "AUTH")
                await writer.WriteLineAsync(RejectSmtp ? "535 " + Credential : "235 Authenticated");
            else if (verb == "DATA")
            {
                await writer.WriteLineAsync("354 Start mail input");
                var body = new StringBuilder();
                while (await reader.ReadLineAsync(Token) is { } data && data != ".")
                    body.Append(data.StartsWith("..", StringComparison.Ordinal) ? data[1..] : data).Append("\r\n");
                Sent.Add(body.ToString());
                await writer.WriteLineAsync("250 OK");
            }
            else if (verb == "QUIT")
            {
                await writer.WriteLineAsync("221 Bye");
                return;
            }
            else
                await writer.WriteLineAsync("250 OK");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        try { await Task.WhenAll(_connections).WaitAsync(TimeSpan.FromSeconds(5)); }
        finally
        {
            _stop.Dispose();
            _root.Delete(recursive: true);
        }
    }
}
