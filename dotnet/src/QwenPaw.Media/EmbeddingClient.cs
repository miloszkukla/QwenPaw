using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Media;

/// <summary>Text embeddings for the memory service. The host chooses the model and expected vector space.</summary>
public sealed class EmbeddingClient
{
    private readonly EmbeddingOptions _options;
    private readonly MediaTransport _transport;
    private readonly string _url;
    private readonly string _model;

    public EmbeddingClient(EmbeddingOptions options) : this(options, MediaTransport.Shared) { }

    internal EmbeddingClient(EmbeddingOptions options, MediaTransport transport)
    {
        ArgumentNullException.ThrowIfNull(options);
        MediaTransport.Validate(options.Model, options.KeyVariable, options.TimeoutSeconds);
        if (!Enum.IsDefined(options.Backend) || options.Dimensions is < 1 or > 32768 ||
            options.MaxInputLength is < 1 or > 1000000)
            throw new ArgumentException("Choose a supported embedding backend, vector dimension and input length.");
        _options = options;
        _transport = transport;
        _model = options.Model.Trim();

        var root = MediaTransport.Base(options.BaseUrl);
        switch (options.Backend)
        {
            case EmbeddingBackend.OpenAI:
                _url = MediaTransport.OpenAI(root, "/embeddings");
                break;
            case EmbeddingBackend.Ollama:
                if (root.EndsWith("/v1", StringComparison.Ordinal))
                    root = root[..^3];
                _url = root.EndsWith("/api/embed", StringComparison.Ordinal) ? root
                    : root.EndsWith("/api", StringComparison.Ordinal) ? root + "/embed" : root + "/api/embed";
                break;
            case EmbeddingBackend.Gemini:
                if (_model.StartsWith("models/", StringComparison.Ordinal))
                    _model = _model[7..];
                if (_model.Length == 0 || _model.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
                    throw new ArgumentException("Choose a Gemini embedding model ID.");
                if (!root.EndsWith("/v1beta", StringComparison.Ordinal) && !root.EndsWith("/v1", StringComparison.Ordinal))
                    root += "/v1beta";
                _url = root + "/models/" + _model;
                break;
            default:
                var family = options.Backend == EmbeddingBackend.DashScope ? "text-embedding" : "multimodal-embedding";
                const string compatible = "/compatible-mode/v1";
                if (root.EndsWith(compatible, StringComparison.Ordinal))
                    root = root[..^compatible.Length];
                if (!root.EndsWith("/api/v1", StringComparison.Ordinal))
                    root += "/api/v1";
                _url = $"{root}/services/embeddings/{family}/{family}";
                break;
        }
    }

    /// <summary>Can be passed directly as a MemoryEmbedder delegate.</summary>
    public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken = default) =>
        (await EmbedManyAsync([text], cancellationToken).ConfigureAwait(false))[0];

    public Task<IReadOnlyList<float[]>> EmbedManyAsync(IReadOnlyList<string> texts, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(texts);
        cancellationToken.ThrowIfCancellationRequested();
        if (texts.Count is < 1 or > 10 || texts.Any(t => string.IsNullOrWhiteSpace(t) || t.Length > _options.MaxInputLength)
            || texts.Sum(t => (long)t.Length) > 1_000_000)
            throw new ArgumentException("Send one to ten nonempty texts within the configured input limit.", nameof(texts));
        var input = texts.ToArray();
        return MediaTransport.RunAsync(_options.TimeoutSeconds, ct => SendAsync(input, ct), cancellationToken);
    }

    private async Task<IReadOnlyList<float[]>> SendAsync(string[] texts, CancellationToken token)
    {
        string url = _url;
        object payload;
        bool gemini = _options.Backend == EmbeddingBackend.Gemini;
        switch (_options.Backend)
        {
            case EmbeddingBackend.DashScope:
                payload = new { model = _model, input = new { texts } };
                break;
            case EmbeddingBackend.DashScopeMultimodal:
                payload = new { model = _model, input = new { contents = texts.Select(text => new { text }) } };
                break;
            case EmbeddingBackend.Gemini:
                object Embed(string text) => new
                {
                    model = "models/" + _model, content = new { parts = new[] { new { text } } }
                };
                url += texts.Length == 1 ? ":embedContent" : ":batchEmbedContents";
                payload = texts.Length == 1 ? Embed(texts[0]) : new { requests = texts.Select(Embed) };
                break;
            default:
                var args = new Dictionary<string, object>
                {
                    ["model"] = _model, ["input"] = texts.Length == 1 ? texts[0] : texts
                };
                if (_options.Backend == EmbeddingBackend.OpenAI && _options.UseDimensions)
                    args.Add("dimensions", _options.Dimensions);
                if (_options.Backend == EmbeddingBackend.Ollama)
                    args.Add("truncate", false);
                payload = args;
                break;
        }

        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        var root = await _transport.PostAsync(url, content, _options.KeyVariable, gemini, token).ConfigureAwait(false);
        var vectors = new float[texts.Length][];
        if (gemini && texts.Length == 1)
        {
            vectors[0] = Vector(Field(Field(root, "embedding"), "values"));
            return vectors;
        }
        var entries = _options.Backend switch
        {
            EmbeddingBackend.OpenAI => Field(root, "data"),
            EmbeddingBackend.DashScope or EmbeddingBackend.DashScopeMultimodal => Field(Field(root, "output"), "embeddings"),
            _ => Field(root, "embeddings")
        };
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() != texts.Length)
            throw new MediaException("The service returned an unexpected number of embeddings.");
        int position = 0;
        foreach (var entry in entries.EnumerateArray())
        {
            token.ThrowIfCancellationRequested();
            var index = Field(entry, "index");
            if (index.ValueKind == JsonValueKind.Undefined)
                index = Field(entry, "text_index");
            int slot = position++;
            if (index.ValueKind != JsonValueKind.Undefined &&
                (index.ValueKind != JsonValueKind.Number || !index.TryGetInt32(out slot)))
                throw new MediaException("The embedding service returned an invalid index.");
            if (slot < 0 || slot >= texts.Length || vectors[slot] != null)
                throw new MediaException("The embedding service returned duplicate or out-of-range indices.");
            vectors[slot] = Vector(_options.Backend switch
            {
                EmbeddingBackend.Ollama => entry,
                EmbeddingBackend.Gemini => Field(entry, "values"),
                _ => Field(entry, "embedding")
            });
        }
        return vectors;
    }

    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private float[] Vector(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Array)
            throw new MediaException("The embedding vector is missing.");
        if (values.GetArrayLength() != _options.Dimensions)
            throw new DimensionMismatch(_options.Dimensions, values.GetArrayLength());
        var result = new float[_options.Dimensions];
        int i = 0;
        foreach (var item in values.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetSingle(out var value) || !float.IsFinite(value))
                throw new MediaException("The embedding contains an invalid number.");
            result[i++] = value;
        }
        return result;
    }

    public async Task<EmbeddingCheck> CheckAsync(CancellationToken cancellationToken = default)
    {
        const string probe = "QwenPaw embedding connection test";
        long start = Stopwatch.GetTimestamp();
        try
        {
            var vector = await EmbedAsync(probe[..Math.Min(probe.Length, _options.MaxInputLength)], cancellationToken)
                .ConfigureAwait(false);
            return new(true, _options.Dimensions, vector.Length, Stopwatch.GetElapsedTime(start), "Embedding service available.");
        }
        catch (Exception ex) when (ex is MediaException or TimeoutException)
        {
            return new(false, _options.Dimensions, (ex as DimensionMismatch)?.Actual, Stopwatch.GetElapsedTime(start), ex.Message);
        }
    }

    private sealed class DimensionMismatch(int expected, int actual)
        : MediaException($"Expected {expected} embedding dimensions and received {actual}.")
    {
        internal int Actual => actual;
    }
}
