using System.Buffers.Binary;

namespace QwenPaw.Creative;

public sealed record ImageRequest(string Prompt, string? Size = null, int Count = 1, string? Quality = null,
    string? Model = null, string? NegativePrompt = null, bool PromptExtend = true)
{
    public override string ToString() => nameof(ImageRequest);
}

public sealed record WanTextRequest(string Prompt, string Resolution = "720P", string Ratio = "16:9",
    int Duration = 5, string? NegativePrompt = null, string? AudioUrl = null, bool PromptExtend = true)
{
    public override string ToString() => nameof(WanTextRequest);
}

public sealed record WanFrameRequest(string Prompt, ImageReference? FirstFrame = null, ImageReference? LastFrame = null,
    string? DrivingAudioUrl = null, string? FirstClipUrl = null, string Resolution = "720P", int Duration = 5,
    bool PromptExtend = true)
{
    public override string ToString() => nameof(WanFrameRequest);
}

public sealed record WanReferenceRequest(string Prompt, IReadOnlyList<ImageReference> ReferenceImages,
    IReadOnlyList<string>? ReferenceVideos = null, ImageReference? FirstFrame = null, string Resolution = "720P",
    string Ratio = "16:9", int Duration = 5, bool PromptExtend = true)
{
    public override string ToString() => nameof(WanReferenceRequest);
}

/// <summary>Choose bytes from an approved source or a public URL for the provider. No filesystem paths are accepted.</summary>
public sealed class ImageReference
{
    internal string Value { get; }
    internal int InlineBytes { get; }

    private ImageReference(string value, int bytes) => (Value, InlineBytes) = (value, bytes);

    public static ImageReference FromUrl(string url) => new(CreativeUrls.Reference(url), 0);

    public static ImageReference FromBytes(ReadOnlyMemory<byte> data)
    {
        if (data.Length is < 1 or > CreativeAsset.ImageLimit)
            throw new ArgumentOutOfRangeException(nameof(data), "Choose a reference image up to 16 MiB.");
        var copy = data.ToArray();
        string media = CreativeAsset.ImageType(copy) ??
            throw new ArgumentException("Choose a PNG, JPEG or WebP reference.", nameof(data));
        return new($"data:{media};base64,{Convert.ToBase64String(copy)}", copy.Length);
    }
}

/// <summary>In-memory output for a trusted host to import or save after an explicit request.</summary>
public sealed record CreativeAsset(string Name, string MediaType, byte[] Data)
{
    internal const int ImageLimit = 16 * 1024 * 1024;
    internal const int VideoLimit = 32 * 1024 * 1024;
    internal const int TotalImageLimit = 48 * 1024 * 1024;

    internal static string? ImageType(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 24 && data[..8].SequenceEqual<byte>([137, 80, 78, 71, 13, 10, 26, 10]) &&
            data[12..].StartsWith("IHDR"u8) && BinaryPrimitives.ReadUInt32BigEndian(data[8..]) == 13)
        {
            uint width = BinaryPrimitives.ReadUInt32BigEndian(data[16..]);
            uint height = BinaryPrimitives.ReadUInt32BigEndian(data[20..]);
            return width is >= 1 and <= 16384 && height is >= 1 and <= 16384 &&
                (long)width * height <= 64 * 1024 * 1024 ? "image/png" : null;
        }
        if (data.Length >= 6 && data[0] == 255 && data[1] == 216 && data[2] == 255 && data[^2] == 255 && data[^1] == 217)
            return "image/jpeg";
        if (data.Length >= 20 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBPVP8"u8) &&
            data[15] is 32 or 76 or 88 && BinaryPrimitives.ReadUInt32LittleEndian(data[4..]) == data.Length - 8)
            return "image/webp";
        return null;
    }

    internal static CreativeAsset Image(string prefix, byte[] bytes, string? declared = null)
    {
        string? type = ImageType(bytes);
        if (type == null || bytes.Length > ImageLimit || declared != null && declared != "application/octet-stream" && declared != type)
            throw new CreativeException("The image response has an invalid type or size.");
        string extension = type switch { "image/png" => "png", "image/jpeg" => "jpg", _ => "webp" };
        return new($"{prefix}_{Guid.NewGuid():N}.{extension}", type, bytes);
    }
}
