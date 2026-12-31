using System.Net;
using System.Net.Http.Headers;
using System.Text;
using QwenPaw.Workspace;

namespace QwenPaw.Memory.Tests;

public sealed class ResourceGuardTests : ResourceFixture
{
    [Theory]
    [InlineData(AutoResourceKind.DailyPaper)]
    [InlineData(AutoResourceKind.AutoFin)]
    public async Task DisabledOperationsNeverConstructAClientReadFilesOrInvokeAModel(AutoResourceKind kind)
    {
        var service = new MemoryService(Workspace, (_, _) => throw new InvalidOperationException());
        var disabled = new AutoResourceOptions(UseSummarizer: true, Force: true);
        var report = await service.RunResourceAsync(kind, Day, disabled, () => throw new InvalidOperationException(),
            new Clock(Time), Ct);
        Assert.True(report.Skipped);
        Assert.Empty(report.Evidence);
        Assert.Empty(report.Changes);
        Assert.Null(report.DigestPath);
        Assert.Empty(Workspace.ListFiles());
        Assert.DoesNotContain(service.Tools, t => t.Name is "daily_paper" or "auto_fin");
    }

    [Fact]
    public async Task PublicMethodsDefaultToNoNetworkAndRequireAnApprovedModel()
    {
        Assert.True((await Memory.DailyPaperAsync(Day, new(), Ct)).Skipped);
        Assert.True((await Memory.AutoFinAsync(Day, new(), Ct)).Skipped);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Run(options: Approved with { UseSummarizer = true }));
        Assert.Empty(Requests);
    }

    [Fact]
    public async Task OptionsRejectInvalidBoundsOrCredentialsBeforeAnyDownload()
    {
        foreach (var options in new[]
        {
            Approved with { WindowHours = double.NaN }, Approved with { WindowHours = 0 },
            Approved with { WindowHours = 169 }, Approved with { HistoryDays = -1 },
            Approved with { HistoryDays = 366 }, Approved with { WeeklyWeight = double.PositiveInfinity },
            Approved with { WeeklyWeight = -1 }, Approved with { Topics = "password=unsafe-value" },
            Approved with { Topics = new string('a', 513) }, Approved with { Topics = "<script>" },
            Approved with { Topics = string.Join(",", Enumerable.Range(1, 17)) }
        })
            await Assert.ThrowsAsync<ArgumentException>(() => Run(options: options));
        Assert.Empty(Requests);
    }

    [Theory]
    [InlineData("http://huggingface.co/path")]
    [InlineData("https://huggingface.co.invalid/path")]
    [InlineData("https://huggingface.co:10443/path")]
    [InlineData("https://huggingface.co@127.0.0.1/")]
    [InlineData("https://user@huggingface.co/")]
    [InlineData("https://hf-mirror.com/papers")]
    [InlineData("https://www.cls.cn/telegraph")]
    [InlineData("https://localhost/")]
    [InlineData("file:///example")]
    public async Task EveryDownloadMustBelongToAnExplicitlyApprovedProvider(string url)
    {
        using var source = new ResourceSource(AutoResourceKind.DailyPaper, false, Handler);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => source.JsonAsync(url, Ct));
        Assert.Empty(Requests);
    }

    [Theory]
    [InlineData("redirect")]
    [InlineData("changed-address")]
    [InlineData("partial")]
    [InlineData("wrong-type")]
    [InlineData("length")]
    [InlineData("truncated")]
    [InlineData("encoding")]
    [InlineData("streaming")]
    [InlineData("duplicate")]
    [InlineData("depth")]
    public async Task UnsafeResponsesFailBeforeAnyWrite(string failure)
    {
        Override = _ =>
        {
            var response = Json(Array.Empty<object>());
            switch (failure)
            {
                case "redirect":
                    response.StatusCode = HttpStatusCode.Found;
                    response.Headers.Location = new Uri("https://other.invalid/example");
                    break;
                case "changed-address":
                    response.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://127.0.0.1");
                    break;
                case "partial": response.StatusCode = HttpStatusCode.PartialContent; break;
                case "wrong-type": response.Content.Headers.ContentType = new("text/plain"); break;
                case "length": response.Content.Headers.ContentLength = 2 * 1024 * 1024 + 1; break;
                case "truncated": response.Content.Headers.ContentLength = 20; break;
                case "encoding": response.Content.Headers.ContentEncoding.Add("unknown"); break;
                case "streaming":
                    response.Content = new StreamContent(new NonSeekable(new byte[2 * 1024 * 1024 + 1]));
                    response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    break;
                case "duplicate": response.Content = new StringContent("[{\"id\":1,\"id\":2}]", Encoding.UTF8, "application/json"); break;
                case "depth": response.Content = new StringContent(new string('[', 25) + new string(']', 25), Encoding.UTF8, "application/json"); break;
            }
            return response;
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => Run());
        Assert.Single(Requests);
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task RunBudgetCapsPaginationEvenForAnEndlessChangingFeed()
    {
        Override = _ => News(Row(Requests.Count, Requests.Count));
        await Assert.ThrowsAsync<InvalidDataException>(() => Finance());
        Assert.Equal(64, Requests.Count);
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task AggregateBytesAreCountedAcrossResponses()
    {
        byte[] response = new byte[ResourceSource.MaxPdfBytes];
        Override = _ => Bytes(response, "application/pdf");
        using var source = new ResourceSource(AutoResourceKind.DailyPaper, false, Handler);
        for (int i = 0; i < 4; i++)
            Assert.Equal(response.Length, (await source.PdfAsync(PaperId, Ct)).Length);
        await Assert.ThrowsAsync<InvalidDataException>(() => source.PdfAsync(PaperId, Ct));
        Assert.Equal(4, Requests.Count);
    }

    [Fact]
    public async Task CancellationInterruptsNetworkAndReleasesTheWorkspaceForAnotherRun()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        HttpMessageHandler Slow() => new FixtureHandler(async (_, token) =>
        {
            started.SetResult();
            await Task.Delay(Timeout.Infinite, token);
            throw new InvalidOperationException();
        });
        var running = Memory.RunResourceAsync(AutoResourceKind.AutoFin, Day, Approved, Slow,
            new Clock(Time), cancel.Token);
        await started.Task.WaitAsync(Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Empty(Workspace.ListFiles());
        Override = _ => News(Row(7, 120), Row(8, 90000));
        Assert.Single((await Finance()).Changes);
    }

    [Fact]
    public async Task CancellationWillNotCommitALateModelResponse()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deferred = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Override = _ => News(Row(7, 120), Row(8, 90000));
        var service = new MemoryService(Workspace, (_, _) =>
        {
            started.SetResult();
            return deferred.Task;
        });
        var running = Run(AutoResourceKind.AutoFin, Approved with { UseSummarizer = true }, service, token: cancel.Token);
        await started.Task.WaitAsync(Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(5), Ct));
        deferred.SetResult("Returned after cancellation.");
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task SimultaneousCallsAcrossServiceInstancesPerformOneSummary()
    {
        int calls = 0;
        async Task<string> Summarize(string _, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            await Task.Yield();
            token.ThrowIfCancellationRequested();
            return "Reviewed.";
        }
        Override = _ => News(Row(7, 120), Row(8, 90000));
        var options = Approved with { UseSummarizer = true };
        var results = await Task.WhenAll(Finance(options, new MemoryService(Workspace, Summarize)),
            Finance(options, new MemoryService(new WorkspaceService(Workspace.Root), Summarize)));
        Assert.Single(results, r => r.Skipped);
        Assert.Single(results, r => r.Changes.Count == 1);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task FeedCredentialsCannotBecomeEvidenceOrReachSummarizer()
    {
        Summary = "password=unsafe-value";
        var service = new MemoryService(Workspace, (_, _) => throw new InvalidOperationException());
        await Assert.ThrowsAsync<InvalidDataException>(() => Run(options: Approved with { UseSummarizer = true }, memory: service));
        Assert.Empty(Workspace.ListFiles());
    }

    [Fact]
    public async Task ReceiptCannotBeCopiedToAnotherDateOrUsedForAnUnapprovedDestination()
    {
        Override = _ => News(Row(4, 120), Row(5, 87000));
        string original = Assert.Single((await Finance()).Changes).Content;
        const string alternate = "memory/2026-12-30/auto_fin.md";
        await Workspace.WriteTextAsync(alternate, original, Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Memory.ResourceEvidenceAsync(alternate, Ct));
        string header = original.Split('\n').Single(line => line.StartsWith("<!-- resource-v1 ", StringComparison.Ordinal));
        var fields = header.Split(' ');
        string json = Encoding.UTF8.GetString(Convert.FromBase64String(fields[3]));
        json = json.Replace("https://www.cls.cn/detail/4", "https://unapproved.invalid/news");
        string data = Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
        string body = original.Split(header + "\n")[1].Split("\n<!-- /resource:auto -->")[0];
        string forged = original.Replace(fields[3], data).Replace(fields[2], MemoryMarkdown.Revision(data + "\n" + body));
        await Workspace.WriteTextAsync(Financial, forged, Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => Memory.ResourceEvidenceAsync(Financial, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => Finance());
        Assert.Single(Requests);
    }

    private sealed class NonSeekable(byte[] data) : MemoryStream(data)
    {
        public override bool CanSeek => false;
    }
}
