using System.Security.Cryptography;
using System.Text.Json;
using QwenPaw.Creative;
using QwenPaw.Creator;
using QwenPaw.Runtime;

namespace QwenPaw.Host;

public enum CreationMode { Image, TextVideo, FrameVideo, ReferenceVideo }

public sealed record CreationRequest(CreativeOptions Connection, CreationMode Mode, string Prompt,
    string? Size = null, int Count = 1, string? Quality = null, string? Model = null, string? NegativePrompt = null,
    bool PromptExtend = true, string Resolution = "720P", string Ratio = "16:9", int Seconds = 5)
{
    public override string ToString() => nameof(CreationRequest);
}

public sealed record CreationSource(string Id, string Name, long Bytes, string Sha256);

public sealed record CreationReview(string AgentId, string ProjectId, string ProjectName, int Version,
    DateTimeOffset UpdatedAt, Uri Endpoint, string Model, CreationRequest Request, IReadOnlyList<CreationSource> Inputs);

public sealed class CreationPlan
{
    private Func<CancellationToken, Task<IReadOnlyList<CreatorAsset>>>? _send;
    public CreationReview Review { get; }
    public string Sha256 { get; }

    internal CreationPlan(CreationReview review, Func<CancellationToken, Task<IReadOnlyList<CreatorAsset>>> send)
    {
        Review = review;
        Sha256 = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(review, PawHost.Json)));
        _send = send;
    }

    public Task<IReadOnlyList<CreatorAsset>> SubmitAsync(string approval, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!Sha256.Equals(approval, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The generation details changed. Review the current request first.");
        var send = Interlocked.Exchange(ref _send, null) ??
            throw new InvalidOperationException("This generation request was already submitted.");
        return send(token);
    }
}

public sealed partial class PawHost
{
    internal Func<CreativeOptions, CreativeClient> CreativeClientFactory { get; init; } = options => new(options);

    public async Task<CreationPlan> PrepareCreationAsync(string agentId, string projectId, CreationRequest request,
        IReadOnlyList<string> imageIds, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(imageIds);
        var connection = request.Connection.Validate();
        if (!connection.Silent) throw new ArgumentException("Creator accepts silent video output only.");
        bool video = connection.Provider == CreativeProvider.Wan27;
        if (!Enum.IsDefined(request.Mode) || video != (request.Mode != CreationMode.Image))
            throw new ArgumentException("Choose the matching image or video provider.");
        if (video && (request.Size != null || request.Quality != null || request.Model != null || request.Count != 1 ||
            request.Mode != CreationMode.TextVideo && request.NegativePrompt != null ||
            request.Mode == CreationMode.FrameVideo && request.Ratio != "16:9"))
            throw new ArgumentException("Unsupported options for the chosen video operation.");
        if (!video && (request.Resolution != "720P" || request.Ratio != "16:9" || request.Seconds != 5 || connection.Ffmpeg != null))
            throw new ArgumentException("Video settings require Wan 2.7.");
        if (imageIds.Count > 16 || imageIds.Distinct(StringComparer.Ordinal).Count() != imageIds.Count)
            throw new ArgumentException("Select distinct reference images in the desired order.");
        var ids = imageIds.ToArray();
        if (request.Mode == CreationMode.TextVideo && ids.Length != 0 ||
            request.Mode == CreationMode.FrameVideo && ids.Length is not (1 or 2) ||
            request.Mode == CreationMode.ReferenceVideo && ids.Length is < 1 or > 5)
            throw new ArgumentException("Text video takes no images. Choose one or two ordered frames, or one to five references.");

        var id = Agent(agentId).Id;
        using var lease = WorkspaceLease.Acquire(Root, id);
        var creator = Creator(id);
        var project = await creator.GetAsync(projectId, token).ConfigureAwait(false);
        var selected = ids.Select(key => project.Assets.SingleOrDefault(a => a.Id == key && a.Kind == CreatorAssetKind.Image)
            ?? throw new ArgumentException("Choose images from this project.")).ToArray();
        if (selected.Sum(a => a.Size) > 32L * 1024 * 1024)
            throw new ArgumentException("Choose at most 32 MiB of input images.");
        var inputs = new List<ImageReference>();
        foreach (var asset in selected)
            inputs.Add(ImageReference.FromBytes(await creator.ReadAssetAsync(projectId, asset.Id, token).ConfigureAwait(false)));
        var client = CreativeClientFactory(connection);
        Uri endpoint;
        string model;
        Func<CancellationToken, Task<IReadOnlyList<CreativeAsset>>> generate;
        if (video)
        {
            var operation = request.Mode switch
            {
                CreationMode.TextVideo => client.PrepareVideo(new WanTextRequest(request.Prompt, request.Resolution,
                    request.Ratio, request.Seconds, request.NegativePrompt, PromptExtend: request.PromptExtend)),
                CreationMode.FrameVideo => client.PrepareVideo(new WanFrameRequest(request.Prompt, inputs[0],
                    inputs.ElementAtOrDefault(1), Resolution: request.Resolution, Duration: request.Seconds,
                    PromptExtend: request.PromptExtend)),
                _ => client.PrepareVideo(new WanReferenceRequest(request.Prompt, inputs, Resolution: request.Resolution,
                    Ratio: request.Ratio, Duration: request.Seconds, PromptExtend: request.PromptExtend))
            };
            endpoint = operation.Endpoint;
            model = operation.Model;
            generate = async ct => [await operation.SubmitAsync(ct).ConfigureAwait(false)];
        }
        else
        {
            var operation = client.PrepareImages(new(request.Prompt, request.Size, request.Count, request.Quality,
                request.Model, request.NegativePrompt, request.PromptExtend), inputs.Count == 0 ? null : inputs);
            endpoint = operation.Endpoint;
            model = operation.Model;
            generate = operation.SubmitAsync;
        }

        long maxBytes = video ? 32L * 1024 * 1024 : Math.Min(48, 16 * request.Count) * 1024L * 1024;
        if (project.Assets.Length + request.Count > 256 || project.Assets.Sum(a => a.Size) + maxBytes > 512L * 1024 * 1024)
            throw new InvalidOperationException("Make room in the project for the maximum possible output before submitting.");
        var sources = selected.Select(a => new CreationSource(a.Id, a.Name, a.Size, a.Sha256)).ToList().AsReadOnly();
        var review = new CreationReview(id, project.Id, project.Name, project.Version, project.UpdatedAt, endpoint, model, request, sources);
        return new CreationPlan(review, async ct =>
        {
            using var guard = WorkspaceLease.Acquire(Root, id);
            var active = await Creator(Agent(id).Id).GetAsync(projectId, ct).ConfigureAwait(false);
            if (active.Version != review.Version || active.UpdatedAt != review.UpdatedAt ||
                selected.Any(asset => !active.Assets.Contains(asset)))
                throw new InvalidOperationException("The project changed. Review the current project before submitting.");
            var output = await generate(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            try
            {
                return await creator.AddGeneratedAsync(projectId,
                    output.Select(o => (o.Name, o.MediaType, o.Data)).ToArray(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or
                InvalidDataException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException("The provider completed the request but local import failed. " +
                    "Check the provider before resubmitting.", ex);
            }
        });
    }
}
