using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace QwenPaw.Browser.Tests;

/// <summary>Ephemeral synthetic content served only to the loopback interface.</summary>
internal sealed class LocalSite : IAsyncDisposable
{
    private readonly TcpListener socket = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stop = new();
    private readonly Task serve;
    internal string Origin { get; }
    internal string? OtherOrigin { get; init; }
    internal ConcurrentBag<string> Requests { get; } = new();
    internal TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal LocalSite()
    {
        socket.Start();
        Origin = $"http://127.0.0.1:{((IPEndPoint)socket.LocalEndpoint).Port}";
        serve = AcceptAsync();
    }

    private async Task AcceptAsync()
    {
        var requests = new List<Task>();
        try
        {
            while (true)
                requests.Add(ReplyAsync(await socket.AcceptTcpClientAsync(stop.Token)));
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        await Task.WhenAll(requests);
    }

    private async Task ReplyAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                string? first = await reader.ReadLineAsync(stop.Token);
                if (first == null) return;
                while (await reader.ReadLineAsync(stop.Token) is { Length: > 0 }) { }
                string path = first.Split(' ')[1];
                Requests.Add(path);
                if (path == "/slow")
                {
                    Blocked.TrySetResult();
                    await Task.Delay(Timeout.Infinite, stop.Token);
                }
                string header = path == "/redirect"
                    ? $"302 Found\r\nLocation: {OtherOrigin}/blocked"
                    : "200 OK";
                string body = path switch
                {
                    "/next" => "<title>Two</title><h1>Another page</h1>",
                    "/state" => "<title>State</title><p id=out></p><script>out.innerText=localStorage.getItem('value')||'empty'</script>",
                    "/store" => "<title>Store</title><script>localStorage.setItem('value','retained')</script>",
                    "/image" => $"<title>Guard</title><img src='{OtherOrigin}/foreign.png'><p>Safe page</p>",
                    "/popup" => $"<title>Guard</title><button onclick=\"window.open('{OtherOrigin}/popup')\">Open</button>",
                    _ => """
                        <!doctype html>
                        <html><head><meta charset="utf-8"><title>One</title></head>
                        <body>
                        <h1>Case résumé</h1>
                        <label for="field">Project name</label>
                        <input id="field" placeholder="Type a name">
                        <button onclick="output.innerText=field.value">Save</button>
                        <button disabled>Disabled</button>
                        <p id="output">Waiting</p>
                        <label><input id="flag" type="checkbox"> Active</label>
                        <select id="sort"><option value="old">Old</option><option value="new">New</option></select>
                        <a href="/next">More</a>
                        <input id="secret" type="password" value="sensitive-test-value">
                        <input id="code" autocomplete="one-time-code">
                        <input id="upload" type="file">
                        <div hidden id="hidden">invisible</div>
                        </body></html>
                        """
                };
                byte[] bytes = Encoding.UTF8.GetBytes(body);
                byte[] headers = Encoding.ASCII.GetBytes($"HTTP/1.1 {header}\r\nConnection: close\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\n\r\n");
                await stream.WriteAsync(headers, stop.Token);
                await stream.WriteAsync(bytes, stop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        socket.Stop();
        await serve;
        stop.Dispose();
    }
}
