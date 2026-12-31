using System.Net;
using System.Text;
using QwenPaw.Core;
using QwenPaw.Providers;
using Xunit.Abstractions;

namespace QwenPaw.Local.Tests;

public sealed class VerifiedAssetTests(ITestOutputHelper output)
{
    private sealed class AssetsFactAttribute : FactAttribute
    {
        public AssetsFactAttribute(string variable)
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(variable)))
                Skip = $"Set {variable} to run the optional local artifact check.";
        }
    }

    private sealed class FileHandler(string directory) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Requests++;
            var name = Path.GetFileName(request.RequestUri!.LocalPath);
            var path = Path.Combine(directory, name);
            if (!File.Exists(path) && name == "llama-b13866-bin-ubuntu-x64.tar.gz")
                path = Path.Combine(directory, "llama.tar.gz");
            if (!File.Exists(path) && name == RuntimeRelease.Flash.FileName)
                path = Path.Combine(directory, "QwenPaw.gguf");
            return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(File.OpenRead(path)) });
        }
    }

    [AssetsFact("QWENPAW_TEST_PICCOLO_ARCHIVES")]
    public async Task PiccoloBundlesMatchTheCompleteInstalledTreeOnEveryCpuAndMetalTarget()
    {
        var assets = Environment.GetEnvironmentVariable("QWENPAW_TEST_PICCOLO_ARCHIVES")!;
        foreach (var release in PiccoloRelease.Supported)
        {
            var name = release.Bundle.FileName;
            var archive = Path.Combine(assets, name);
            if (!File.Exists(archive) && Environment.GetEnvironmentVariable("QWENPAW_TEST_PICCOLO_ASSETS") is { } source)
                archive = Path.Combine(source, name);
            Assert.Equal(release.Size, new FileInfo(archive).Length);
            Assert.Equal(release.Sha256, await RuntimeArchive.HashAsync(archive, default));
            var temp = Directory.CreateTempSubdirectory("qwenpaw-piccolo-");
            try
            {
                var bundle = Path.Combine(temp.FullName, "runtime");
                await RuntimeArchive.ExtractAsync(release, archive, bundle, default);
                var metadata = Path.Combine(bundle, "qwenpaw-runtime.json");
                var manifest = System.Text.Json.JsonElement.Parse(await File.ReadAllBytesAsync(metadata));
                Assert.Equal(PiccoloRelease.Version, manifest.GetProperty("release").GetString());
                Assert.Contains(manifest.GetProperty("target").GetString()!, name);
                Assert.Contains(manifest.GetProperty("capabilities").EnumerateArray(), c => c.GetString() == "piccolo");
                await File.AppendAllTextAsync(metadata, " ");
                Assert.False(await RuntimeArchive.VerifyAsync(release, bundle, default));
                output.WriteLine($"Verified Piccolo {release.Platform}.");
            }
            finally
            {
                temp.Delete(true);
            }
        }
    }

    [AssetsFact("QWENPAW_TEST_PICCOLO_ASSETS")]
    public async Task PiccoloUsesExistingWeightsInPlaceAndAdvertisesOnlyDecisionsWithoutInference()
    {
        var assets = Path.GetFullPath(Environment.GetEnvironmentVariable("QWENPAW_TEST_PICCOLO_ASSETS")!);
        var model = Path.Combine(assets, PiccoloRelease.Model.FileName);
        if (!File.Exists(model))
            model = Path.Combine(assets, "Piccolo-4B.gguf");
        var temp = Directory.CreateTempSubdirectory("qwenpaw-piccolo-");
        try
        {
            var handler = new FileHandler(assets);
            using var client = new HttpClient(handler);
            var installer = new PiccoloInstaller(temp.FullName, client);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            var files = await installer.InstallRuntimeAsync(model, cancellationToken: timeout.Token);
            Assert.Equal(1, handler.Requests);
            Assert.Equal(model, files.ModelPath);
            Assert.False(File.Exists(installer.Location.ModelPath));
            var server = await PiccoloServer.StartAsync(files, 2, timeout.Token);
            await using (server)
            {
                Assert.True(server.IsRunning);
                Assert.Equal(2, server.Threads);
                Assert.True(server.ProcessId > 0);
            }
            Assert.False(server.IsRunning);
            Assert.Equal(1, handler.Requests);
        }
        finally
        {
            temp.Delete(true);
        }
    }

    [AssetsFact("QWENPAW_TEST_RUNTIME_ARCHIVES")]
    public async Task VerifiedBundlesExtractAndDetectLocalTampering()
    {
        var assets = Environment.GetEnvironmentVariable("QWENPAW_TEST_RUNTIME_ARCHIVES")!;
        foreach (var release in RuntimeRelease.Supported)
        {
            var directory = release.Platform == "linux-x64" && !File.Exists(Path.Combine(assets, release.Bundle.FileName))
                ? Environment.GetEnvironmentVariable("QWENPAW_TEST_LOCAL_ASSETS") ?? assets : assets;
            var handler = new FileHandler(directory);
            using var client = new HttpClient(handler);
            var temp = Directory.CreateTempSubdirectory("qwenpaw-archive-");
            try
            {
                var installer = new LocalModelInstaller(temp.FullName, client, release);
                var custom = Path.Combine(temp.FullName, "custom.gguf");
                await File.WriteAllBytesAsync(custom, "GGUF"u8.ToArray());
                var files = await installer.InstallRuntimeAsync(custom);
                Assert.True(File.Exists(files.ServerPath));
                Assert.Equal(custom, files.ModelPath);
                Assert.Equal(1, handler.Requests);
                await installer.InstallRuntimeAsync(custom);
                Assert.Equal(1, handler.Requests);
                var bundle = Path.GetDirectoryName(files.ServerPath)!;
                Assert.True(await RuntimeArchive.VerifyAsync(release, bundle, default));
                await File.WriteAllBytesAsync(Path.Combine(bundle, "libextra"), [0]);
                Assert.False(await RuntimeArchive.VerifyAsync(release, bundle, default));
                await Assert.ThrowsAsync<InvalidDataException>(() => LocalModelServer.StartAsync(files));
                output.WriteLine($"Verified {release.Platform}.");
            }
            finally
            {
                temp.Delete(true);
            }
        }
    }

    [AssetsFact("QWENPAW_TEST_LOCAL_ASSETS")]
    public async Task InstallsFromLocalFilesStartsAProtectedServerAndStreamsRealInference()
    {
        var assets = Path.GetFullPath(Environment.GetEnvironmentVariable("QWENPAW_TEST_LOCAL_ASSETS")!);
        var directory = Path.Combine(assets, "test-install-" + Guid.NewGuid().ToString("N"));
        var handler = new FileHandler(assets);
        using var client = new HttpClient(handler);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            var installer = new LocalModelInstaller(directory, client);
            var files = await installer.InstallAsync(cancellationToken: timeout.Token);
            Assert.True(installer.IsInstalled);
            Assert.Equal(2, handler.Requests);
            Assert.Equal(files, await installer.InstallAsync(cancellationToken: timeout.Token));
            Assert.Equal(2, handler.Requests);

            var server = await LocalModelServer.StartAsync(files,
                new(ContextSize: 4096, MaxTokens: 128, Threads: 2), timeout.Token);
            var profile = server.Profile;
            var loop = new AgentLoop(client);
            await using (server)
            {
                Assert.True(server.IsRunning);
                Assert.True(new Uri(profile.BaseUrl).IsLoopback);
                Assert.Null(Environment.GetEnvironmentVariable(profile.KeyVariable!));
                using var anonymous = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
                using var denied = await anonymous.GetAsync(profile.BaseUrl + "/models", timeout.Token);
                Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
                Assert.Contains(profile.Model, await loop.ListModelsAsync(profile, timeout.Token));
                var request = new TurnRequest(profile, [new(Role.User, "What is 2 + 2? Answer only with a digit.")], []);
                var streamed = new StringBuilder();
                ChatMessage? final = null;
                await foreach (var item in loop.RunAsync(request, (_, _) => throw new InvalidOperationException(), timeout.Token))
                {
                    if (item.Kind == TurnEventKind.Text)
                        streamed.Append(item.Text);
                    if (item.Kind == TurnEventKind.Message)
                        final = item.Message;
                }
                Assert.False(string.IsNullOrWhiteSpace(streamed.ToString()));
                Assert.Equal(streamed.ToString(), final?.Text);
                output.WriteLine($"Local response: {final!.Text}");
                await VerifyToolTurnAsync(loop, profile, timeout.Token);
                await Assert.ThrowsAsync<ProviderException>(() =>
                    loop.ListModelsAsync(profile with { BaseUrl = "https://other.invalid/v1" }, timeout.Token));
                Assert.Equal(2, handler.Requests);
            }
            Assert.False(server.IsRunning);
            await server.DisposeAsync();
            await Assert.ThrowsAsync<ProviderException>(() => loop.ListModelsAsync(profile, timeout.Token));
            Assert.Equal(2, handler.Requests);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private async Task VerifyToolTurnAsync(AgentLoop loop, ProviderProfile profile, CancellationToken token)
    {
        var history = new List<ChatMessage>
        {
            new(Role.System, "Use the supplied tool for factual lookups. Call it once for a file and return the exact text the tool gives you, without added explanation."),
            new(Role.User, "Read notes.md with the read_file tool and return its exact contents.")
        };
        var tool = new ToolDefinition("read_file", "Read the contents of a file in the user's workspace.",
            """{"type":"object","properties":{"path":{"type":"string","description":"File name"}},"required":["path"]}""");
        var turn = new TurnRequest(profile with { Temperature = 0 }, [], [tool], MaxSteps: 3,
            RefreshContext: (_, _) => Task.FromResult<IReadOnlyList<ChatMessage>>(history));
        int calls = 0;
        Task<ChatMessage> Execute(ToolCall call, CancellationToken cancellationToken)
        {
            Assert.Equal(tool.Name, call.Name);
            Assert.Equal("notes.md", System.Text.Json.JsonElement.Parse(call.Arguments).GetProperty("path").GetString());
            calls++;
            return Task.FromResult(new ChatMessage(Role.Tool, "Hummingbird 1741"));
        }

        await foreach (var e in loop.RunAsync(turn, Execute, token))
            if (e.Message is { } message)
                history.Add(message);
        Assert.Equal(1, calls);
        Assert.Equal(Role.Assistant, history[^1].Role);
        Assert.Contains("Hummingbird 1741", history[^1].Text);
        output.WriteLine("The model consumed a tool result through refreshed context.");
    }
}
