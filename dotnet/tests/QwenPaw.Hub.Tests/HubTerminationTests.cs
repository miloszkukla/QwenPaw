using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace QwenPaw.Hub.Tests;

public sealed class HubTerminationTests
{
    private const string Delta = "partial-before-sigterm";
    private const string AddressPrefix = "Trusted local Hub listening on ";

    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int SendSignal(int pid, int signal);

    [Fact]
    public async Task SigtermDrainsAnActiveProviderAndSettlesUsageBeforeReleasingTheHubRoot()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "Requires Unix SIGTERM.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(60));
        var home = Directory.CreateTempSubdirectory("qw-hub-termination-");
        try
        {
            string root = Path.Combine(home.FullName, "hub");
            string password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
            HubUser owner;
            using (var db = new HubDatabase(root))
                owner = new HubAccounts(db).InitializeAdmin("owner", password);

            var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var provider = OpenAiServer(home.FullName, aborted, deadline.Token);
            try
            {
                await provider.StartAsync(deadline.Token);
                var endpoint = Loopback(Assert.Single(provider.Urls));
                await ExerciseCliAsync(home.FullName, root, endpoint, password, aborted.Task, deadline.Token);
                CheckRootAndUsage(root, owner);
            }
            finally
            {
                await deadline.CancelAsync();
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try { await provider.StopAsync(stop.Token); }
                finally { await provider.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None); }
            }
        }
        finally
        {
            home.Delete(recursive: true);
        }
    }

    private static WebApplication OpenAiServer(string home, TaskCompletionSource aborted, CancellationToken deadline)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = home, Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        var app = builder.Build();
        app.MapGet("/v1/models", () => new { data = new[] { new { id = "tiny" } } });
        app.MapPost("/v1/chat/completions", async (HttpContext context) =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline, context.RequestAborted);
            var body = await context.Request.ReadFromJsonAsync<JsonElement>(lifetime.Token);
            if (body.GetProperty("model").GetString() != "tiny" || !body.GetProperty("stream").GetBoolean())
            {
                context.Response.StatusCode = 400;
                return;
            }

            context.Response.ContentType = "text/event-stream";
            var chunk = new { choices = new[] { new { index = 0, delta = new { content = Delta } } } };
            await context.Response.WriteAsync($"data: {JsonSerializer.Serialize(chunk)}\n\n", lifetime.Token);
            await context.Response.Body.FlushAsync(lifetime.Token);
            // Do not complete the event stream or report usage. Only the CLI can abort the upstream request.
            try { await Task.Delay(Timeout.InfiniteTimeSpan, lifetime.Token); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
                aborted.TrySetResult();
            }
        });
        return app;
    }

    private static Process StartCli(string home, string root, Uri provider)
    {
        string host = Path.GetFullPath("../../../dotnet", RuntimeEnvironment.GetRuntimeDirectory());
        var start = new ProcessStartInfo(host)
        {
            UseShellExecute = false,
            WorkingDirectory = home,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.Environment.Clear();
        start.Environment["HOME"] = home;
        start.Environment["TMPDIR"] = home;
        start.Environment["DOTNET_CLI_HOME"] = home;
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        // A project reference may copy the CLI assembly without its runtime files. Use this test host's graph.
        string tests = typeof(HubTerminationTests).Assembly.Location;
        string[] args =
        [
            "exec", "--runtimeconfig", Path.ChangeExtension(tests, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(tests, ".deps.json"), typeof(QwenPaw.Cli.Program).Assembly.Location,
            "hub", "serve", "--root", root, "--trusted-local", "--port", "0",
            "--local-endpoint", new Uri(provider, "/v1").AbsoluteUri, "--model", "tiny"
        ];
        foreach (string arg in args)
            start.ArgumentList.Add(arg);
        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start the CLI.");
    }

    private static Uri Loopback(string value)
    {
        var address = new Uri(value);
        Assert.Equal(Uri.UriSchemeHttp, address.Scheme);
        Assert.Equal("127.0.0.1", address.Host);
        Assert.Empty(address.UserInfo);
        Assert.True(address.Port > 0);
        return address;
    }

    private static async Task<Uri> ReadAddressAsync(StreamReader output, CancellationToken token)
    {
        while (await output.ReadLineAsync(token) is { } line)
            if (line.StartsWith(AddressPrefix, StringComparison.Ordinal))
                return Loopback(line[AddressPrefix.Length..]);
        throw new InvalidOperationException("CLI closed stdout before announcing the Hub.");
    }

    private static async Task ExerciseCliAsync(string home, string root, Uri provider, string password,
        Task aborted, CancellationToken token)
    {
        using var child = StartCli(home, root, provider);
        try
        {
            child.StandardInput.Close();
            var errors = child.StandardError.ReadToEndAsync(token);
            var hub = await ReadAddressAsync(child.StandardOutput, token);
            var output = child.StandardOutput.ReadToEndAsync(token);
            using var http = new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false
            }) { BaseAddress = hub };
            using var login = await http.PostAsJsonAsync("/api/auth/login", new { username = "owner", password }, token);
            login.EnsureSuccessStatusCode();
            var session = await login.Content.ReadFromJsonAsync<JsonElement>(token);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/console/chat")
            {
                Content = JsonContent.Create(new { session_id = "termination", prompt = "Hold this stream open" })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.GetProperty("token").GetString());
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(token));
            await WaitForDeltaAsync(reader, token);

            // Keep the downstream reader open until after exit, so the client cannot trigger cancellation.
            Assert.False(aborted.IsCompleted);
            Assert.False(child.HasExited);
            Assert.True(child.Id > 1 && child.Id != Environment.ProcessId);
            const int sigterm = 15;
            Assert.Equal(0, SendSignal(child.Id, sigterm));
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(token);
            drain.CancelAfter(TimeSpan.FromSeconds(15));
            await Task.WhenAll(child.WaitForExitAsync(drain.Token), aborted.WaitAsync(drain.Token));
            Assert.Equal(0, child.ExitCode);
            await Task.WhenAll(output, errors).WaitAsync(drain.Token);

            using var probe = new TcpClient(AddressFamily.InterNetwork);
            var closed = await Assert.ThrowsAsync<SocketException>(async () =>
                await probe.ConnectAsync(IPAddress.Loopback, hub.Port, drain.Token));
            Assert.Equal(SocketError.ConnectionRefused, closed.SocketErrorCode);
        }
        finally
        {
            if (!child.HasExited)
            {
                try { child.Kill(entireProcessTree: false); }
                catch (InvalidOperationException) when (child.HasExited) { }
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await child.WaitForExitAsync(cleanup.Token);
            }
        }
    }

    private static async Task WaitForDeltaAsync(StreamReader reader, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal))
                continue;
            var item = JsonSerializer.Deserialize<JsonElement>(line.AsSpan(6));
            if (item.TryGetProperty("text", out var text) && text.GetString() == Delta)
                return;
        }
        Assert.Fail("Hub stream ended before delivering the local provider delta.");
    }

    private static void CheckRootAndUsage(string root, HubUser owner)
    {
        using var db = new HubDatabase(root);
        Assert.Equal(owner, new HubAccounts(db).GetUser(owner.UserId));
        // Inspect before constructing HubBudgets, whose crash recovery could mask an unsettled reservation.
        using var connection = db.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT user_id, model, status, reserved, charged, actual FROM hub_model_requests";
        using var rows = query.ExecuteReader();
        Assert.True(rows.Read());
        Assert.Equal(owner.UserId, rows.GetString(0));
        Assert.Equal("tiny", rows.GetString(1));
        Assert.Equal("conservative", rows.GetString(2));
        Assert.Equal(8192 + 512, rows.GetInt64(3));
        Assert.Equal(rows.GetInt64(3), rows.GetInt64(4));
        Assert.Equal(0, rows.GetInt64(5));
        Assert.False(rows.Read());
    }
}
