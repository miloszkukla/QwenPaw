using System.Globalization;
using System.Text.Json;

namespace QwenPaw.Creative;

/// <summary>One configured provider. Only an explicit method call submits a generation or edit.</summary>
public sealed partial class CreativeClient
{
    private readonly CreativeOptions _options;
    private readonly CreativeTransport _transport;

    public CreativeClient(CreativeOptions options) : this(options, CreativeTransport.Shared) { }

    internal CreativeClient(CreativeOptions options, CreativeTransport transport)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Validate();
        _transport = transport;
    }

    public Task<IReadOnlyList<CreativeAsset>> GenerateAsync(ImageRequest request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return PrepareImages(request).SubmitAsync(cancellationToken);
    }

    public Task<IReadOnlyList<CreativeAsset>> EditAsync(ImageRequest request, IReadOnlyList<ImageReference> references,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(references);
        cancellationToken.ThrowIfCancellationRequested();
        return PrepareImages(request, references).SubmitAsync(cancellationToken);
    }

    public CreativeOperation<IReadOnlyList<CreativeAsset>> PrepareImages(ImageRequest request,
        IReadOnlyList<ImageReference>? references = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool edit = references != null;
        bool gpt = _options.Provider == CreativeProvider.GptImage2;
        if (!gpt && _options.Provider != CreativeProvider.QwenImage)
            throw new InvalidOperationException("Choose an image provider for this request.");
        CheckPrompt(request.Prompt, gpt ? 32000 : 10000);
        string operation = gpt ? edit ? CreativeOptions.Edit : CreativeOptions.Generate : CreativeOptions.Qwen;
        var endpoint = _options.Endpoint(operation);
        string[] inputs = references == null ? [] : Images(references, gpt ? 16 : 3, gpt);
        object payload = gpt ? GptBody(request, inputs) : QwenBody(request, inputs);
        string model = request.Model ?? (gpt ? "gpt-image-2" : "qwen-image-2.0-pro");
        return new(endpoint, model, Submit);

        Task<IReadOnlyList<CreativeAsset>> Submit(CancellationToken token) =>
            _transport.RunAsync<IReadOnlyList<CreativeAsset>>(_options, async (key, ct) =>
        {
            var response = await _transport.SubmitAsync(_options, operation, payload, key, ct).ConfigureAwait(false);
            if (gpt)
            {
                var entries = response.GetProperty("data");
                if (entries.GetArrayLength() != 1)
                    throw new CreativeException("Expected one image in the provider response.");
                byte[] bytes = entries[0].GetProperty("b64_json").GetBytesFromBase64();
                return [CreativeAsset.Image(edit ? "gpt_image2_edit" : "gpt_image2", bytes)];
            }

            var urls = QwenUrls(response, key, request.Count);
            var results = new List<CreativeAsset>(urls.Length);
            int remaining = CreativeAsset.TotalImageLimit;
            foreach (var url in urls)
            {
                var image = await _transport.DownloadAsync(url, Math.Min(remaining, CreativeAsset.ImageLimit), ct)
                    .ConfigureAwait(false);
                results.Add(CreativeAsset.Image(edit ? "qwen_image_edit" : "qwen_image_gen", image.Bytes, image.Type));
                remaining -= image.Bytes.Length;
            }
            return results;
        }, token);
    }

    private static void CheckPrompt(string prompt, int maximum)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > maximum || prompt.Contains('\0'))
            throw new ArgumentException($"Choose a nonempty prompt of at most {maximum} characters.", nameof(prompt));
    }

    private static void CheckNegative(string? text, int limit)
    {
        if (text != null && (text.Length > limit || text.Contains('\0')))
            throw new ArgumentException($"Limit the negative prompt to {limit} characters.");
    }

    private static string[] Images(IReadOnlyList<ImageReference> images, int maximum, bool gpt = false)
    {
        ArgumentNullException.ThrowIfNull(images);
        int count = images.Count;
        if (count < 1 || count > maximum)
            throw new ArgumentException($"Choose between 1 and {maximum} reference images.");
        var result = new string[count];
        int total = 0;
        for (int i = 0; i < count; i++)
        {
            var item = images[i] ?? throw new ArgumentException("A reference image is missing.");
            total += item.InlineBytes;
            if (total > 32 * 1024 * 1024 || !gpt && item.InlineBytes > 7 * 1024 * 1024)
                throw new ArgumentException("The selected reference images exceed the inline upload limit.");
            result[i] = item.Value;
        }
        return result;
    }

    private static object GptBody(ImageRequest request, string[] references)
    {
        if (request.Model is not (null or "gpt-image-2") || request.Count != 1 ||
            !string.IsNullOrEmpty(request.NegativePrompt) || !request.PromptExtend)
            throw new ArgumentException("GPT Image 2 supports one output and no Qwen prompt settings.");
        string size = request.Size ?? "1024x1024";
        if (size is not ("1024x1024" or "1024x1536" or "1536x1024" or "auto") &&
            (references.Length != 0 || size is not ("1024x1792" or "1792x1024")))
            throw new ArgumentException("Choose a supported GPT image size.");
        string quality = request.Quality ?? "auto";
        if (quality is not ("auto" or "low" or "medium" or "high"))
            throw new ArgumentException("Choose a supported GPT image quality.");
        return new
        {
            model = "gpt-image-2",
            prompt = request.Prompt,
            size,
            quality,
            n = 1,
            images = references.Length == 0 ? null : references.Select(url => new { image_url = url }).ToArray()
        };
    }

    private static object QwenBody(ImageRequest request, string[] references)
    {
        bool edit = references.Length != 0;
        string model = request.Model ?? "qwen-image-2.0-pro";
        bool series2 = model is "qwen-image-2.0-pro" or "qwen-image-2.0-pro-2026-04-22" or
            "qwen-image-2.0-pro-2026-03-03" or "qwen-image-2.0" or "qwen-image-2.0-2026-03-03";
        bool supported = series2 || (edit
            ? model is "qwen-image-edit-max" or "qwen-image-edit-max-2026-01-16" or "qwen-image-edit-plus" or
                "qwen-image-edit-plus-2025-12-15" or "qwen-image-edit-plus-2025-10-30" or "qwen-image-edit"
            : model is "qwen-image-max" or "qwen-image-max-2025-12-30" or "qwen-image-plus" or
                "qwen-image-plus-2026-01-09" or "qwen-image");
        if (!supported || request.Quality != null)
            throw new ArgumentException("Choose a Qwen-Image model for the selected operation and omit GPT quality.");
        bool multiple = series2 || model.StartsWith("qwen-image-edit-plus", StringComparison.Ordinal);
        if (request.Count < 1 || request.Count > (multiple ? 6 : 1))
            throw new ArgumentException("Unsupported output count for this Qwen-Image model.");
        if (model == "qwen-image-edit" && references.Length != 1)
            throw new ArgumentException("The basic Qwen edit model requires a single reference.");
        CheckNegative(request.NegativePrompt, 2000);
        string? size = request.Size;
        if (string.IsNullOrEmpty(size))
            size = edit ? null : series2 ? "2048*2048" : "1328*1328";
        if (size != null)
        {
            string[] parts = size.Length <= 10 ? size.Split('*') : [];
            if (parts.Length != 2 || !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height) ||
                width is < 128 or > 8192 || height is < 128 or > 8192 || width * height is < 262144 or > 4194304)
                throw new ArgumentException("Use Qwen image dimensions such as 2048*2048 within the supported pixel range.");
        }

        var content = new List<object>();
        foreach (var image in references)
            content.Add(new { image });
        content.Add(new { text = request.Prompt });
        return new
        {
            model,
            input = new { messages = new[] { new { role = "user", content } } },
            parameters = new
            {
                n = request.Count,
                size,
                watermark = false,
                prompt_extend = request.PromptExtend,
                negative_prompt = string.IsNullOrEmpty(request.NegativePrompt) ? null : request.NegativePrompt
            }
        };
    }

    private static Uri[] QwenUrls(JsonElement output, string key, int maximum)
    {
        if (output.TryGetProperty("results", out var nested))
            output = nested;
        var urls = new List<Uri>(maximum);
        foreach (var choice in output.GetProperty("choices").EnumerateArray())
        {
            foreach (var item in choice.GetProperty("message").GetProperty("content").EnumerateArray())
            {
                if (!item.TryGetProperty("image", out var image))
                    continue;
                if (urls.Count == maximum)
                    throw new CreativeException("The provider returned more images than requested.");
                urls.Add(CreativeTransport.DownloadUrl(image.GetString(), key));
            }
        }
        if (urls.Count == 0)
            throw new CreativeException("The provider returned no downloadable images.");
        return urls.ToArray();
    }
}
