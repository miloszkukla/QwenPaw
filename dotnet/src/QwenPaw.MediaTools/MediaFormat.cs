using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using QwenPaw.Workspace;

namespace QwenPaw.MediaTools;

internal enum MediaKind { Image, Audio, Video, Document }

internal sealed record MediaDetails(MediaKind Kind, string Mime, int? Width = null, int? Height = null,
    double? Duration = null, int? Channels = null);

internal static partial class MediaFormat
{
    private const int MaxParts = 4096;
    private const int MaxSeconds = 3600;

    internal static MediaDetails Inspect(string name, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string extension = Path.GetExtension(name).ToLowerInvariant();
        return extension switch
        {
            ".png" => Png(bytes, token),
            ".jpg" or ".jpeg" => Jpeg(bytes, token),
            ".gif" => Gif(bytes, token),
            ".webp" => WebP(bytes, token),
            ".bmp" => Bitmap(bytes),
            ".wav" => Wave(bytes, token),
            ".mp3" => Mp3(bytes, token),
            ".flac" => Flac(bytes, token),
            ".ogg" or ".opus" => Ogg(bytes, extension == ".opus", token),
            ".mp4" or ".mov" or ".m4a" => IsoMedia(bytes, extension, token),
            ".webm" or ".mkv" => Matroska(bytes, extension == ".webm", token),
            ".txt" or ".log" or ".md" or ".csv" or ".tsv" or ".json" or ".yaml" or ".yml" or
                ".srt" or ".vtt" => Text(bytes, extension, token),
            _ => throw new InvalidDataException()
        };
    }

    private static MediaDetails Text(byte[] bytes, string extension, CancellationToken token)
    {
        Require(bytes.Length <= MediaToolService.MaxViewBytes);
        var text = new UTF8Encoding(false, true).GetString(bytes);
        Require(!text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')));
        if (WorkspaceService.ContainsCredentials(text)) throw new UnauthorizedAccessException();
        if (extension == ".json")
        {
            using var json = JsonDocument.Parse(text.TrimStart('\ufeff'),
                new JsonDocumentOptions { MaxDepth = 32, AllowDuplicateProperties = false });
            int budget = 32_768;
            CheckJson(json.RootElement, null, ref budget, token);
        }
        string mime = extension switch
        {
            ".md" => "text/markdown", ".csv" => "text/csv", ".tsv" => "text/tab-separated-values",
            ".json" => "application/json", ".yaml" or ".yml" => "application/yaml",
            ".srt" => "application/x-subrip", ".vtt" => "text/vtt", _ => "text/plain"
        };
        return new(MediaKind.Document, mime);
    }

    private static void CheckJson(JsonElement value, string? key, ref int budget, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Require(--budget >= 0 && key is null or { Length: <= 256 });
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in value.EnumerateObject()) CheckJson(item.Value, item.Name, ref budget, token);
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray()) CheckJson(item, key, ref budget, token);
        }
        else if (WorkspaceService.ContainsCredentials(key + "=" + value))
            throw new UnauthorizedAccessException();
    }

    private static void Dimensions(int width, int height)
    {
        Require(width is > 0 and <= 8192 && height is > 0 and <= 8192 && (long)width * height <= 16_777_216);
    }

    private static MediaDetails Audio(string mime, int channels, int rate, double seconds)
    {
        Require(channels is >= 1 and <= 8 && rate is >= 8000 and <= 192000 &&
            double.IsFinite(seconds) && seconds is > 0 and <= MaxSeconds);
        return new(MediaKind.Audio, mime, Duration: seconds, Channels: channels);
    }

    private static void Require(bool valid)
    {
        if (!valid) throw new InvalidDataException();
    }

    private static int Big16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16BigEndian(data);
    private static int Little16(ReadOnlySpan<byte> data) => BinaryPrimitives.ReadUInt16LittleEndian(data);
    private static int Big32(ReadOnlySpan<byte> data) => checked((int)BinaryPrimitives.ReadUInt32BigEndian(data));
    private static int Little32(ReadOnlySpan<byte> data) => checked((int)BinaryPrimitives.ReadUInt32LittleEndian(data));
    private static int Little24(ReadOnlySpan<byte> data) => data[0] | data[1] << 8 | data[2] << 16;
    private static int Big24(ReadOnlySpan<byte> data) => data[0] << 16 | data[1] << 8 | data[2];

    private static ReadOnlySpan<byte> RiffChunk(ref ReadOnlySpan<byte> data, out string type)
    {
        Require(data.Length >= 8);
        type = Encoding.ASCII.GetString(data[..4]);
        int size = Little32(data[4..]);
        Require(size <= data.Length - 8 - (size & 1));
        var chunk = data.Slice(8, size);
        data = data[(8 + size + (size & 1))..];
        return chunk;
    }

    private static readonly uint[] PngCrc = CrcTable(reflected: true);
    private static readonly uint[] OggCrc = CrcTable(reflected: false);

    private static uint[] CrcTable(bool reflected)
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = reflected ? i : i << 24;
            for (int bit = 0; bit < 8; bit++)
                value = reflected
                    ? value >> 1 ^ ((value & 1) != 0 ? 0xedb88320u : 0u)
                    : value << 1 ^ ((value & 0x80000000u) != 0 ? 0x04c11db7u : 0u);
            table[i] = value;
        }
        return table;
    }
}
