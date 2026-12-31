using QwenPaw.Memory;
using QwenPaw.Workspace;
using static QwenPaw.Media.Tests.ServiceFixture;

namespace QwenPaw.Media.Tests;

public sealed class EmbeddingTests
{
    private static readonly EmbeddingOptions Options = new(EmbeddingBackend.OpenAI, Root, "memory-model", 2, Variable);

    [Theory]
    [InlineData(EmbeddingBackend.OpenAI, "/v1/embeddings")]
    [InlineData(EmbeddingBackend.Gemini, "/v1beta/models/memory-model:batchEmbedContents")]
    [InlineData(EmbeddingBackend.DashScope, "/api/v1/services/embeddings/text-embedding/text-embedding")]
    [InlineData(EmbeddingBackend.DashScopeMultimodal, "/api/v1/services/embeddings/multimodal-embedding/multimodal-embedding")]
    [InlineData(EmbeddingBackend.Ollama, "/api/embed")]
    public async Task SendsNativeBatchesAndRestoresInputOrder(EmbeddingBackend backend, string route)
    {
        string url = backend switch
        {
            EmbeddingBackend.DashScopeMultimodal => Root + "/compatible-mode/v1",
            EmbeddingBackend.DashScope => Root + "/api/v1/",
            EmbeddingBackend.Ollama => Root + "/v1",
            _ => Root
        };
        using var fixture = new ServiceFixture(async (request, token) =>
        {
            Assert.Equal(Root + route, request.RequestUri!.AbsoluteUri);
            var body = await RequestBodyAsync(request, token);
            Assert.Equal(backend == EmbeddingBackend.OpenAI, body.TryGetProperty("dimensions", out _));
            if (backend == EmbeddingBackend.Gemini)
            {
                Assert.Null(request.Headers.Authorization);
                Assert.Equal(Credential, Assert.Single(request.Headers.GetValues("x-goog-api-key")));
                var requests = body.GetProperty("requests");
                Assert.Equal("models/memory-model", requests[0].GetProperty("model").GetString());
                Assert.Equal("第二", requests[1].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
                return Json("""{"embeddings":[{"values":[0,1]},{"values":[-0.5,0]}]}""");
            }
            Assert.False(request.Headers.Contains("x-goog-api-key"));
            Assert.Equal("Bearer " + Credential, request.Headers.Authorization?.ToString());
            Assert.Equal("memory-model", body.GetProperty("model").GetString());
            var input = body.GetProperty("input");
            switch (backend)
            {
                case EmbeddingBackend.DashScope:
                    Assert.Equal("第一", input.GetProperty("texts")[0].GetString());
                    return Json("""{"output":{"embeddings":[{"text_index":1,"embedding":[-0.5,0]},{"text_index":0,"embedding":[0,1]}]}}""");
                case EmbeddingBackend.DashScopeMultimodal:
                    Assert.Equal("第二", input.GetProperty("contents")[1].GetProperty("text").GetString());
                    return Json("""{"output":{"embeddings":[{"index":1,"embedding":[-0.5,0]},{"index":0,"embedding":[0,1]}]}}""");
                case EmbeddingBackend.Ollama:
                    Assert.Equal("第二", input[1].GetString());
                    Assert.False(body.GetProperty("truncate").GetBoolean());
                    return Json("""{"embeddings":[[0,1],[-0.5,0]]}""");
                default:
                    Assert.Equal(2, body.GetProperty("dimensions").GetInt32());
                    Assert.Equal("第一", input[0].GetString());
                    return Json("""{"data":[{"index":1,"embedding":[-0.5,0]},{"index":0,"embedding":[0,1]}]}""");
            }
        });
        var client = new EmbeddingClient(Options with { Backend = backend, BaseUrl = url, UseDimensions = true },
            fixture.Transport);
        var vectors = await client.EmbedManyAsync(["第一", "第二"]);
        Assert.Equal(2, vectors.Count);
        Assert.Equal([0f, 1f], vectors[0]);
        Assert.Equal([-0.5f, 0f], vectors[1]);
        Assert.Equal(1, fixture.Requests);
    }

    [Fact]
    public async Task GeminiSingleUsesEmbedContentWithoutSendingUnconfiguredCredentials()
    {
        using var fixture = new ServiceFixture(async (request, token) =>
        {
            Assert.Equal(Root + "/v1/models/memory-model:embedContent", request.RequestUri!.AbsoluteUri);
            Assert.False(request.Headers.Contains("x-goog-api-key"));
            var body = await RequestBodyAsync(request, token);
            Assert.Equal("hello", body.GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString());
            return Json("""{"embedding":{"values":[0.25,1]}}""");
        });
        var options = new EmbeddingOptions(EmbeddingBackend.Gemini, Root + "/v1", "models/memory-model", 2);
        var result = await new EmbeddingClient(options, fixture.Transport).EmbedAsync("hello");
        Assert.Equal([0.25f, 1], result);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(5, false)]
    public async Task ProbeReportsConfiguredAndActualDimensions(int configured, bool success)
    {
        using var fixture = new ServiceFixture(async (request, token) =>
        {
            Assert.Equal(Root + "/custom/embeddings", request.RequestUri!.AbsoluteUri);
            var body = await RequestBodyAsync(request, token);
            Assert.False(body.TryGetProperty("dimensions", out _));
            Assert.Equal("Qwen", body.GetProperty("input").GetString());
            return Json("""{"data":[{"embedding":[1,2]}]}""");
        });
        var client = new EmbeddingClient(Options with
        {
            BaseUrl = Root + "/custom/embeddings/", Dimensions = configured, MaxInputLength = 4
        }, fixture.Transport);
        var check = await client.CheckAsync();
        Assert.Equal(success, check.Success);
        Assert.Equal(configured, check.ConfiguredDimensions);
        Assert.Equal(2, check.ActualDimensions);
        Assert.Equal(1, fixture.Requests);
    }

    [Theory]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"embedding":"bad"}]}""")]
    [InlineData("""{"data":[{"embedding":[0,null]}]}""")]
    [InlineData("""{"data":[{"embedding":[1,1e555]}]}""")]
    [InlineData("""{"data":[{"embedding":[0,"0"]}]}""")]
    [InlineData("""{"data":[{"embedding":[1,2],"index":-1}]}""")]
    [InlineData("""{"data":[{"embedding":[1,2],"index":"0"}]}""")]
    [InlineData("""{"data":[{"embedding":[1,2],"index":1}]}""")]
    [InlineData("""{"data":[{"embedding":[1,2],"embedding":[2,1]}]}""")]
    public async Task RejectsMalformedOrNonFiniteVectors(string response)
    {
        using var fixture = new ServiceFixture(response);
        var client = new EmbeddingClient(Options, fixture.Transport);
        await Assert.ThrowsAnyAsync<MediaException>(() => client.EmbedAsync("hello"));
    }

    [Fact]
    public async Task DuplicateIndicesAreRejected()
    {
        using var fixture = new ServiceFixture("""{"data":[{"index":1,"embedding":[0,1]},{"index":1,"embedding":[1,0]}]}""");
        var client = new EmbeddingClient(Options, fixture.Transport);
        await Assert.ThrowsAsync<MediaException>(() => client.EmbedManyAsync(["one", "two"]));
    }

    [Fact]
    public async Task RejectsIncompleteOrUnboundedRequestsBeforeSending()
    {
        using var fixture = new ServiceFixture("{}");
        var client = new EmbeddingClient(Options with { MaxInputLength = 3 }, fixture.Transport);
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedAsync("    "));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedAsync("long"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedManyAsync([]));
        await Assert.ThrowsAsync<ArgumentException>(() => client.EmbedManyAsync(Enumerable.Repeat("a", 11).ToArray()));
        Assert.Throws<ArgumentException>(() => new EmbeddingClient(Options with { Dimensions = 0 }));
        Assert.Throws<ArgumentException>(() => new EmbeddingClient(Options with { Backend = EmbeddingBackend.Gemini, Model = "../x" }));
        Assert.Equal(0, fixture.Requests);
    }

    [Fact]
    public async Task NativeMemorySearchFindsRelatedNotesWithoutKeywordOverlap()
    {
        var temp = Directory.CreateTempSubdirectory("paw-media-memory-");
        try
        {
            using var fixture = new ServiceFixture("""{"data":[{"index":0,"embedding":[1,0]}]}""");
            var client = new EmbeddingClient(Options, fixture.Transport);
            var memory = new MemoryService(new WorkspaceService(temp.FullName), embed: client.EmbedAsync);
            const string path = "memory/transport.md";
            await memory.SaveAsync(path, "The team owns a blue automobile.", null);
            var hit = Assert.Single(await memory.SearchAsync("car"));
            Assert.Equal(path, hit.Path);
            Assert.Null(hit.KeywordRank);
            Assert.Equal(1, hit.SemanticRank);
            Assert.Equal(2, fixture.Requests);
            Assert.True(memory.Tools.Single(t => t.Name == "memory_search").RequiresApproval);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
