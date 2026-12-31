namespace QwenPaw.Creative;

public sealed partial class CreativeClient
{
    private sealed record Media(string type, string url);

    public Task<CreativeAsset> TextToVideoAsync(WanTextRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return PrepareVideo(request).SubmitAsync(cancellationToken);
    }

    public CreativeOperation<CreativeAsset> PrepareVideo(WanTextRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckVideo(request.Prompt, request.Resolution, request.Duration);
        CheckRatio(request.Ratio);
        CheckNegative(request.NegativePrompt, 500);
        var input = new
        {
            prompt = request.Prompt,
            negative_prompt = string.IsNullOrEmpty(request.NegativePrompt) ? null : request.NegativePrompt,
            audio_url = request.AudioUrl == null ? null : CreativeUrls.Reference(request.AudioUrl)
        };
        return Video("wan2.7-t2v-2026-04-25", input, request.Resolution, request.Ratio, request.Duration,
            request.PromptExtend);
    }

    public Task<CreativeAsset> ImageToVideoAsync(WanFrameRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return PrepareVideo(request).SubmitAsync(cancellationToken);
    }

    public CreativeOperation<CreativeAsset> PrepareVideo(WanFrameRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckVideo(request.Prompt, request.Resolution, request.Duration);
        var media = new List<Media>();
        if (request.FirstClipUrl != null)
        {
            if (request.FirstFrame != null || request.LastFrame != null || request.DrivingAudioUrl != null)
                throw new ArgumentException("Supply only the starting clip for continuation.");
            media.Add(new("first_clip", CreativeUrls.Reference(request.FirstClipUrl)));
        }
        else
        {
            if (request.FirstFrame == null || request.LastFrame != null && request.DrivingAudioUrl != null)
                throw new ArgumentException("Choose a first frame and at most one last frame or driving audio.");
            var values = Images(request.LastFrame == null ? [request.FirstFrame] : [request.FirstFrame, request.LastFrame], 2);
            media.Add(new("first_frame", values[0]));
            if (values.Length == 2)
                media.Add(new("last_frame", values[1]));
            if (request.DrivingAudioUrl != null)
                media.Add(new("driving_audio", CreativeUrls.Reference(request.DrivingAudioUrl)));
        }
        return Video("wan2.7-i2v-2026-04-25", new { prompt = request.Prompt, media },
            request.Resolution, null, request.Duration, request.PromptExtend);
    }

    public Task<CreativeAsset> ReferenceToVideoAsync(WanReferenceRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return PrepareVideo(request).SubmitAsync(cancellationToken);
    }

    public CreativeOperation<CreativeAsset> PrepareVideo(WanReferenceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        CheckVideo(request.Prompt, request.Resolution, request.Duration);
        CheckRatio(request.Ratio);
        int images = request.ReferenceImages?.Count ?? 0;
        int videos = request.ReferenceVideos?.Count ?? 0;
        if (images is < 1 or > 5 || videos < 0 || videos > 5 - images)
            throw new ArgumentException("Choose one to five mixed references, including at least one image.");
        var selected = new ImageReference[images + (request.FirstFrame == null ? 0 : 1)];
        for (int i = 0; i < images; i++)
            selected[i] = request.ReferenceImages![i];
        if (request.FirstFrame != null)
            selected[^1] = request.FirstFrame;
        var values = Images(selected, 6);
        var media = new List<Media>();
        for (int i = 0; i < images; i++)
            media.Add(new("reference_image", values[i]));
        for (int i = 0; i < videos; i++)
            media.Add(new("reference_video", CreativeUrls.Reference(request.ReferenceVideos![i])));
        if (request.FirstFrame != null)
            media.Add(new("first_frame", values[^1]));
        return Video("wan2.7-r2v", new { prompt = request.Prompt, media },
            request.Resolution, request.Ratio, request.Duration, request.PromptExtend);
    }

    private void CheckVideo(string prompt, string resolution, int duration)
    {
        if (_options.Provider != CreativeProvider.Wan27)
            throw new InvalidOperationException("Choose Wan 2.7 for video requests.");
        CheckPrompt(prompt, 5000);
        if (resolution is not ("720P" or "1080P"))
            throw new ArgumentException("Choose 720P or 1080P.", nameof(resolution));
        if (duration is < 2 or > 15)
            throw new ArgumentOutOfRangeException(nameof(duration));
        if (_options.Silent)
            _options.RequireFfmpeg();
    }

    private static void CheckRatio(string ratio)
    {
        if (ratio is not ("16:9" or "9:16" or "1:1" or "4:3" or "3:4"))
            throw new ArgumentException("Unsupported Wan aspect ratio.", nameof(ratio));
    }

    private CreativeOperation<CreativeAsset> Video(string model, object input, string resolution, string? ratio,
        int duration, bool extend)
    {
        var payload = new { model, input, parameters = new { resolution, ratio, duration, prompt_extend = extend } };
        return new(_options.Endpoint(CreativeOptions.Wan), model, Submit);

        Task<CreativeAsset> Submit(CancellationToken token) => _transport.RunAsync(_options, async (key, ct) =>
        {
            var output = await _transport.SubmitAsync(_options, CreativeOptions.Wan, payload, key, ct).ConfigureAwait(false);
            var url = CreativeTransport.DownloadUrl(output.GetProperty("video_url").GetString(), key);
            var video = await _transport.DownloadAsync(url, CreativeAsset.VideoLimit, ct).ConfigureAwait(false);
            if (video.Type is not (null or "video/mp4" or "application/octet-stream"))
                throw new CreativeException("Expected an MP4 video.");
            Mp4Tracks.Validate(video.Bytes, silent: false);
            var bytes = _options.Silent
                ? await SilentVideo.CopyAsync(_options.Ffmpeg!, video.Bytes, ct).ConfigureAwait(false)
                : video.Bytes;
            return new CreativeAsset($"wan27_{Guid.NewGuid():N}.mp4", "video/mp4", bytes);
        }, token);
    }
}
