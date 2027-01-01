using System.Net.Http.Headers;
using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Media;

/// <summary>Transcribes a voice attachment using one explicitly selected HTTP or native backend.</summary>
public sealed class TranscriptionClient
{
    public const int MaximumAudioBytes = 24_000_000;
    private readonly MediaTransport? _transport;
    private readonly TranscriptionOptions? _remote;
    private readonly WhisperOptions? _local;
    private readonly string? _url;
    private readonly int _timeout;

    public TranscriptionClient(TranscriptionOptions options) : this(options, MediaTransport.Shared) { }

    internal TranscriptionClient(TranscriptionOptions options, MediaTransport transport)
    {
        ArgumentNullException.ThrowIfNull(options);
        MediaTransport.Validate(options.Model, options.KeyVariable, options.TimeoutSeconds);
        _remote = options with { Language = Language(options.Language) };
        _transport = transport;
        _url = MediaTransport.OpenAI(options.BaseUrl, "/audio/transcriptions");
        _timeout = options.TimeoutSeconds;
    }

    public TranscriptionClient(WhisperOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        NativeWhisper.Validate(options);
        _local = options with { Language = Language(options.Language) };
        _timeout = options.TimeoutSeconds;
    }

    private static string? Language(string? language)
    {
        if (string.IsNullOrEmpty(language) || language.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return null;
        if (language.Length is < 2 or > 3 || !language.All(char.IsAsciiLetter))
            throw new ArgumentException("Choose a two or three letter language code, or auto.", nameof(language));
        return language.ToLowerInvariant();
    }

    public Task<string> TranscribeAsync(Attachment audio, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(audio);
        cancellationToken.ThrowIfCancellationRequested();
        var type = (audio.MediaType ?? "").Split(';', 2)[0].Trim().ToLowerInvariant();
        var format = type switch
        {
            "audio/wav" or "audio/x-wav" or "audio/wave" => "wav",
            "audio/mpeg" or "audio/mp3" => "mp3",
            "audio/flac" or "audio/x-flac" => "flac",
            "audio/ogg" or "audio/opus" or "application/ogg" => "ogg",
            "audio/webm" => "webm",
            "audio/mp4" or "audio/x-m4a" or "audio/m4a" => "m4a",
            "audio/aac" => "aac",
            _ => throw new MediaException("Choose a supported audio attachment.")
        };
        if (string.IsNullOrEmpty(audio.DataBase64) || audio.DataBase64.Length > MaximumAudioBytes / 3 * 4)
            throw new MediaException("Audio must be nonempty and fit within 24 MB.");
        return MediaTransport.RunAsync(_timeout, token =>
            TranscribeAsync(Convert.FromBase64String(audio.DataBase64), format, token), cancellationToken);
    }

    /// <summary>Transcribe an in-memory recording. The caller owns the buffer until this task completes.</summary>
    public Task<string> TranscribeWavAsync(byte[] wav, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wav);
        cancellationToken.ThrowIfCancellationRequested();
        if (wav.Length is <= 44 or > MaximumAudioBytes || !wav.AsSpan(0, 4).SequenceEqual("RIFF"u8) ||
            !wav.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new MediaException("Choose a nonempty WAV recording under 24 MB.");
        return MediaTransport.RunAsync(_timeout, token => TranscribeAsync(wav, "wav", token), cancellationToken);
    }

    /// <summary>Read a host-selected file. Attachment names are never used as paths.</summary>
    public Task<string> TranscribeFileAsync(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new ArgumentException("Choose an existing audio file by absolute path.", nameof(path));
        var format = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" or ".wave" => "wav",
            ".mp3" or ".mpga" or ".mpeg" => "mp3",
            ".flac" => "flac",
            ".ogg" or ".oga" or ".opus" => "ogg",
            ".webm" => "webm",
            ".mp4" or ".m4a" => "m4a",
            ".aac" => "aac",
            _ => throw new MediaException("Choose a supported audio file.")
        };
        return MediaTransport.RunAsync(_timeout, async token =>
        {
            byte[] data;
            await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 16384, true))
                data = await MediaTransport.ReadAsync(stream, MaximumAudioBytes, token).ConfigureAwait(false);
            return await TranscribeAsync(data, format, token).ConfigureAwait(false);
        }, cancellationToken);
    }

    private async Task<string> TranscribeAsync(byte[] data, string format, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (data.Length is 0 or > MaximumAudioBytes)
            throw new MediaException("Audio must be nonempty and fit within 24 MB.");
        string? text;
        if (_local != null)
            text = await NativeWhisper.TranscribeAsync(_local, data, format, token).ConfigureAwait(false);
        else
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(_remote!.Model.Trim()), "model");
            if (_remote.Language != null)
                form.Add(new StringContent(_remote.Language), "language");
            var file = new ByteArrayContent(data);
            file.Headers.ContentType = new MediaTypeHeaderValue(format switch
            {
                "mp3" => "audio/mpeg", "m4a" => "audio/mp4", _ => "audio/" + format
            });
            form.Add(file, "file", "voice." + format);
            var result = await _transport!.PostAsync(_url!, form, _remote.KeyVariable, false, token).ConfigureAwait(false);
            text = result.TryGetProperty("text", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
        }
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1_048_576 || text.Contains('\0'))
            throw new MediaException("No usable transcript was returned.");
        return text.Trim();
    }
}
