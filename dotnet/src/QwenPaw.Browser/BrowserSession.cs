using System.Collections.Concurrent;
using System.Text.Json;

namespace QwenPaw.Browser;

internal sealed class BrowserSession : IAsyncDisposable
{
    private readonly BrowserPolicy policy;
    private readonly DevToolsPipe pipe;
    private readonly ConcurrentDictionary<string, string> attachments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BrowserPage> pages = new(StringComparer.Ordinal);
    private string? current;
    private int sequence;
    internal bool Closed => pipe.Closed;

    private BrowserSession(BrowserPolicy policy)
    {
        this.policy = policy;
        pipe = new DevToolsPipe(policy) { Notification = NotificationAsync };
    }

    internal static async Task<BrowserSession> StartAsync(BrowserPolicy policy, CancellationToken token)
    {
        var session = new BrowserSession(policy);
        try
        {
            await session.pipe.SendAsync("Browser.setDownloadBehavior", new { behavior = "deny" }, null, token);
            // New page targets stay suspended until this session has installed its request guard.
            await session.pipe.SendAsync("Target.setAutoAttach", new
            {
                autoAttach = true,
                waitForDebuggerOnStart = true,
                flatten = true,
                filter = new object[] { new { type = "page" }, new { exclude = true } }
            }, null, token);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private Task NotificationAsync(string method, string? sessionId, JsonElement args)
    {
        switch (method)
        {
            case "Target.attachedToTarget":
                var info = args.GetProperty("targetInfo");
                var target = info.GetProperty("targetId").GetString()!;
                if (sessionId != null || info.TryGetProperty("openerId", out _) ||
                    info.GetProperty("url").GetString() is not ("" or "about:blank"))
                    return SuppressTargetAsync(target, args.GetProperty("sessionId").GetString()!);
                attachments[target] = args.GetProperty("sessionId").GetString()!;
                break;
            case "Target.detachedFromTarget":
                if (args.TryGetProperty("targetId", out var detached))
                    attachments.TryRemove(detached.GetString()!, out _);
                break;
            case "Fetch.requestPaused":
                string? requestId = args.GetProperty("requestId").GetString();
                string url = args.GetProperty("request").GetProperty("url").GetString()!;
                return policy.Allows(url)
                    ? pipe.PostAsync("Fetch.continueRequest", new { requestId }, sessionId)
                    : pipe.PostAsync("Fetch.failRequest", new { requestId, errorReason = "BlockedByClient" }, sessionId);
            case "Page.javascriptDialogOpening":
                return pipe.PostAsync("Page.handleJavaScriptDialog", new { accept = false }, sessionId);
        }
        return Task.CompletedTask;
    }

    private async Task SuppressTargetAsync(string targetId, string sessionId)
    {
        // Chromium can block the opener's renderer while a popup is suspended. Deny
        // all of its requests before allowing the renderer to process target closure.
        await pipe.PostAsync("Network.setBlockedURLs", new { urls = new[] { "*" } }, sessionId);
        await pipe.PostAsync("Runtime.runIfWaitingForDebugger", new { }, sessionId);
        await pipe.PostAsync("Target.closeTarget", new { targetId });
    }

    private async Task<BrowserPage> NewTabAsync(CancellationToken token)
    {
        if (pages.Count >= 12)
            throw new BrowserException("Close a tab before opening another.");
        string? targetId = null;
        if (sequence == 0)
        {
            var result = await pipe.SendAsync("Target.getTargets", null, null, token).ConfigureAwait(false);
            foreach (var target in result.GetProperty("targetInfos").EnumerateArray())
            {
                if (target.GetProperty("type").GetString() == "page" && target.GetProperty("url").GetString() == "about:blank")
                {
                    targetId = target.GetProperty("targetId").GetString();
                    break;
                }
            }
        }
        if (targetId == null)
        {
            var target = await pipe.SendAsync("Target.createTarget", new { url = "about:blank" }, null, token);
            targetId = target.GetProperty("targetId").GetString()!;
        }
        string? sessionId;
        while (!attachments.TryGetValue(targetId, out sessionId))
            await Task.Delay(20, token).ConfigureAwait(false);
        var page = new BrowserPage(pipe, policy, $"t{++sequence}", targetId, sessionId);
        try
        {
            await page.InitializeAsync(token).ConfigureAwait(false);
            pages.Add(page.Id, page);
            current = page.Id;
            return page;
        }
        catch
        {
            if (!token.IsCancellationRequested)
                await pipe.SendAsync("Target.closeTarget", new { targetId }, null, token);
            throw;
        }
    }

    internal async Task<BrowserResult> RunAsync(BrowserCommand command, CancellationToken token)
    {
        foreach (var stale in pages.Values.Where(p => !attachments.ContainsKey(p.TargetId)).ToArray())
            pages.Remove(stale.Id);
        if (current == null || !pages.ContainsKey(current))
            current = pages.Keys.LastOrDefault();
        if (command.Action == "pages")
        {
            var tabs = new List<object>();
            foreach (var tab in pages.Values)
                tabs.Add(new { tabId = tab.Id, active = current == tab.Id, surface = await tab.SurfaceAsync(token) });
            return new(new { tabs });
        }
        BrowserPage page;
        if (command.Action == "new_tab" || current == null && command.Action is "open" or "goto")
        {
            page = await NewTabAsync(token).ConfigureAwait(false);
        }
        else
        {
            var id = command.TabId ?? current;
            if (id == null || !pages.TryGetValue(id, out page!))
                throw new BrowserException("Unknown tab. Open a page or list pages to choose a tab_id.");
        }
        if (command.Action == "close_page")
        {
            await pipe.SendAsync("Target.closeTarget", new { targetId = page.TargetId }, null, token);
            pages.Remove(page.Id);
            if (current == page.Id) current = pages.Keys.LastOrDefault();
            return new(new { closed = page.Id, current });
        }
        if (command.Action == "switch_page")
        {
            await pipe.SendAsync("Target.activateTarget", new { targetId = page.TargetId }, null, token);
            current = page.Id;
        }
        return await page.RunAsync(command, token).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => pipe.DisposeAsync();
}
