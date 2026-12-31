using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Browser;

internal sealed partial class BrowserPage(
    DevToolsPipe pipe, BrowserPolicy policy, string id, string targetId, string sessionId)
{
    internal string Id => id;
    internal string TargetId => targetId;
    private readonly Dictionary<string, int> references = new(StringComparer.Ordinal);
    private string? snapshotLoader;

    private Task<JsonElement> SendAsync(string method, object? parameters, CancellationToken token) =>
        pipe.SendAsync(method, parameters, sessionId, token);

    internal async Task InitializeAsync(CancellationToken token)
    {
        await SendAsync("Page.enable", null, token).ConfigureAwait(false);
        await SendAsync("Network.setBypassServiceWorker", new { bypass = true }, token).ConfigureAwait(false);
        await SendAsync("Network.setCacheDisabled", new { cacheDisabled = true }, token).ConfigureAwait(false);
        await SendAsync("Fetch.enable", new { patterns = new[] { new { urlPattern = "*", requestStage = "Request" } } }, token);
        await SendAsync("Target.setAutoAttach", new { autoAttach = true, waitForDebuggerOnStart = true, flatten = true }, token);
        await SendAsync("Runtime.runIfWaitingForDebugger", null, token).ConfigureAwait(false);
    }

    private sealed record Frame(string Id, string Loader, string Url);

    private async Task<Frame> FrameAsync(CancellationToken token)
    {
        var result = await SendAsync("Page.getFrameTree", null, token).ConfigureAwait(false);
        var frame = result.GetProperty("frameTree").GetProperty("frame");
        return new(frame.GetProperty("id").GetString()!, frame.GetProperty("loaderId").GetString()!,
            frame.GetProperty("url").GetString()! + (frame.TryGetProperty("urlFragment", out var fragment) ? fragment.GetString() : ""));
    }

    private void Check(string url)
    {
        if (url != "about:blank" && !policy.Allows(url))
            throw new BrowserException("This page is unavailable or outside the browser policy. Open a permitted URL.");
    }

    private async Task<int> WorldAsync(Frame frame, CancellationToken token)
    {
        Check(frame.Url);
        var result = await SendAsync("Page.createIsolatedWorld",
            new { frameId = frame.Id, worldName = "QwenPaw" }, token).ConfigureAwait(false);
        return result.GetProperty("executionContextId").GetInt32();
    }

    // Only host-owned function declarations enter the DevTools runtime. All variable data is passed by value.
    private async Task<JsonElement> CallAsync(string function, int context, object? data, string? element, CancellationToken token)
    {
        var args = new Dictionary<string, object>
        {
            ["functionDeclaration"] = function,
            ["arguments"] = new[] { new { value = data } },
            ["returnByValue"] = true,
            ["awaitPromise"] = true
        };
        if (element == null) args["executionContextId"] = context;
        else args["objectId"] = element;
        var response = await SendAsync("Runtime.callFunctionOn", args, token).ConfigureAwait(false);
        if (response.TryGetProperty("exceptionDetails", out _) ||
            !response.GetProperty("result").TryGetProperty("value", out var value))
            throw new BrowserException("The page changed or the element could not be inspected. Refresh the snapshot.");
        return value;
    }

    internal async Task<object> SurfaceAsync(CancellationToken token)
    {
        var frame = await FrameAsync(token).ConfigureAwait(false);
        var world = await WorldAsync(frame, token).ConfigureAwait(false);
        var state = await CallAsync("function(){return {title:document.title.slice(0,512),url:location.href,state:document.readyState}}",
            world, null, null, token).ConfigureAwait(false);
        var url = state.GetProperty("url").GetString()!;
        Check(url);
        return new { tabId = Id, url, title = state.GetProperty("title"), state = state.GetProperty("state") };
    }

    private async Task NavigateAsync(BrowserCommand command, CancellationToken token)
    {
        references.Clear();
        var previous = await FrameAsync(token).ConfigureAwait(false);
        string? loader = null;
        bool changed;
        if (command.Url != null)
        {
            var url = policy.Navigation(command.Url).AbsoluteUri;
            var navigation = await SendAsync("Page.navigate", new { url }, token).ConfigureAwait(false);
            if (navigation.TryGetProperty("errorText", out var error) ||
                navigation.TryGetProperty("isDownload", out var download) && download.GetBoolean())
                throw new BrowserException($"Navigation was blocked or failed ({error}). Check the URL and allowed origins.");
            changed = navigation.TryGetProperty("loaderId", out var pending);
            if (changed) loader = pending.GetString();
        }
        else if (command.Action == "reload")
        {
            await SendAsync("Page.reload", new { ignoreCache = true }, token).ConfigureAwait(false);
            changed = true;
        }
        else
        {
            var history = await SendAsync("Page.getNavigationHistory", null, token).ConfigureAwait(false);
            int next = history.GetProperty("currentIndex").GetInt32() + (command.Action == "go_back" ? -1 : 1);
            var entries = history.GetProperty("entries");
            if (next < 0 || next >= entries.GetArrayLength())
                throw new BrowserException("There is no history entry in this direction.");
            var entry = entries[next];
            var url = entry.GetProperty("url").GetString()!;
            Check(url);
            changed = url != previous.Url;
            await SendAsync("Page.navigateToHistoryEntry", new { entryId = entry.GetProperty("id").GetInt32() }, token);
        }

        Frame frame;
        while (true)
        {
            frame = await FrameAsync(token).ConfigureAwait(false);
            if (!changed || (loader == null ? frame.Loader != previous.Loader || frame.Url != previous.Url : frame.Loader == loader))
                break;
            await Task.Delay(25, token).ConfigureAwait(false);
        }
        var world = await WorldAsync(frame, token).ConfigureAwait(false);
        await CallAsync("""
            async function(){
                if(document.readyState !== 'complete') await new Promise(resolve => addEventListener('load', resolve, {once:true}));
                return true;
            }
            """, world, null, null, token).ConfigureAwait(false);
    }

    internal async Task<BrowserResult> RunAsync(BrowserCommand command, CancellationToken token)
    {
        switch (command.Action)
        {
            case "open":
            case "new_tab":
            case "goto":
            case "go_back":
            case "go_forward":
            case "reload":
                if (command.Url != null || command.Action is "reload" or "go_back" or "go_forward")
                    await NavigateAsync(command, token).ConfigureAwait(false);
                return new(await SurfaceAsync(token).ConfigureAwait(false));
            case "switch_page":
            case "current_surface":
                return new(await SurfaceAsync(token).ConfigureAwait(false));
            case "snapshot":
                return await SnapshotAsync(command.Query, token).ConfigureAwait(false);
            case "screenshot":
                var surface = await SurfaceAsync(token).ConfigureAwait(false);
                var result = await SendAsync("Page.captureScreenshot",
                    new { format = "png", fromSurface = true, captureBeyondViewport = false }, token).ConfigureAwait(false);
                string png = result.GetProperty("data").GetString()!;
                if (png.Length > 8 * 1024 * 1024)
                    throw new BrowserException("The screenshot exceeded the size limit.");
                return new(new { surface, filename = "screenshot.png" }, [new Attachment("screenshot.png", "image/png", png)]);
            default:
                return await InteractAsync(command, token).ConfigureAwait(false);
        }
    }
}
