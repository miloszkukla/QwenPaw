using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace QwenPaw.Creator.Tests;

public sealed partial class CreatorTests
{
    private static byte[] SilentWave()
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write("RIFF"u8);
        writer.Write(16_036);
        writer.Write("WAVEfmt "u8);
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(8000);
        writer.Write(16_000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write("data"u8);
        writer.Write(16_000);
        writer.Write(new byte[16_000]);
        return buffer.ToArray();
    }

    [Fact]
    public async Task BundleContainsPublishedContentAndOnlyRelevantSources()
    {
        var p = await WithImageAsync();
        var source = p.Assets[0];
        var added = await creator.AddAssetAsync(p.Id, "reference.md", "omit-this"u8.ToArray(), Token);
        await creator.SelectAsync(p.Id, [source.Id], Token);
        var cut = await creator.ApplyAsync(p.Id, new CreatorEdit("Approved",
            [new(source.Id, 1250, Caption: "A & B"), new(source.Id, 1500, Caption: "End")]), cancellationToken: Token);
        await creator.ProposeAsync(p.Id, "Different script", new CreatorEdit("Do not export"), cut.Version, Token);
        var result = await creator.ExportAsync(p.Id, cancellationToken: Token);
        Assert.Equal("application/zip", result.MediaType);
        Assert.Equal(cut.Version, result.Version);
        using var archive = new ZipArchive(new MemoryStream(result.Data), ZipArchiveMode.Read);
        Assert.Equal(4, archive.Entries.Count);
        Assert.NotNull(archive.GetEntry("assets/" + source.Id + ".png"));
        Assert.Null(archive.GetEntry("assets/" + added.Assets[1].Id + ".md"));
        using var script = new StreamReader(await archive.GetEntry("script.md")!.OpenAsync(Token));
        Assert.Equal("Approved", await script.ReadToEndAsync(Token));
        using var manifest = new StreamReader(await archive.GetEntry("manifest.json")!.OpenAsync(Token));
        var json = await manifest.ReadToEndAsync(Token);
        Assert.DoesNotContain("Do not export", json);
        Assert.DoesNotContain("omit-this", json);
        Assert.DoesNotContain(StoreRoot, json);
        var info = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal(2750, info.GetProperty("duration_ms").GetInt32());
        Assert.Single(info.GetProperty("assets").EnumerateArray());
        var standalone = await creator.ExportAsync(p.Id, CreatorExportFormat.Timeline, Token);
        Assert.Equal(json, Encoding.UTF8.GetString(standalone.Data));
    }

    [Fact]
    public async Task CaptionsUseTimelineOffsetsAndEscapeMarkup()
    {
        var p = await WithImageAsync();
        var source = p.Assets[0].Id;
        await creator.ApplyAsync(p.Id, new CreatorEdit(Timeline:
            [new(source, 750), new(source, 1500, Caption: "A & B\r\n\r\nNext"), new(source, 3000, Caption: "<end>")]),
            p.Version, Token);
        var export = await creator.ExportAsync(p.Id, CreatorExportFormat.Subtitles, Token);
        string srt = Encoding.UTF8.GetString(export.Data);
        Assert.StartsWith("1\r\n00:00:00,750 --> 00:00:02,250\r\nA &amp; B\r\nNext", srt);
        Assert.Contains("2\r\n00:00:02,250 --> 00:00:05,250\r\n&lt;end&gt;", srt);
        Assert.Equal("application/x-subrip", export.MediaType);
    }

    [Fact]
    public async Task VideoRequiresLocalOptInEvenWhenFfmpegIsInstalled()
    {
        var p = await WithImageAsync();
        await creator.ApplyAsync(p.Id, new CreatorEdit(Timeline: [new(p.Assets[0].Id, 500)]), p.Version, Token);
        Assert.False(creator.CanRenderVideo);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            creator.ExportAsync(p.Id, CreatorExportFormat.Video, Token));
        Assert.Contains("FFmpeg", error.Message);
    }

    public static bool HasMediaTools => File.Exists("/usr/bin/ffmpeg") && File.Exists("/usr/bin/ffprobe");

    [Fact(Skip = "A trusted local FFmpeg and FFprobe installation is required.", SkipUnless = nameof(HasMediaTools))]
    public async Task FfmpegRendersSyntheticImageSoundAndSubtitlesThenTrimsTheResult()
    {
        var p = await WithImageAsync();
        var withAudio = await creator.AddAssetAsync(p.Id, "silence.wav", SilentWave(), Token);
        var editor = new CreatorService(StoreRoot, workspace, "/usr/bin/ffmpeg");
        Assert.True(editor.CanRenderVideo);
        var source = p.Assets[0].Id;
        await editor.ApplyAsync(p.Id, new CreatorEdit(Timeline:
            [new(source, 500, Caption: "Caption [1]; safe", AudioAssetId: withAudio.Assets[1].Id),
             new(source, 500, Caption: "Caption 2", Mute: true)]), withAudio.Version, Token);
        var rendered = await editor.ExportAsync(p.Id, CreatorExportFormat.Video, Token);
        Assert.Equal("video/mp4", rendered.MediaType);
        Assert.True(rendered.Data.AsSpan(4, 4).SequenceEqual("ftyp"u8));
        Assert.Contains("avc1", Encoding.ASCII.GetString(rendered.Data));
        Assert.Contains("mp4a", Encoding.ASCII.GetString(rendered.Data));
        Assert.Contains("tx3g", Encoding.ASCII.GetString(rendered.Data));
        var video = await editor.AddAssetAsync(p.Id, "cut.mp4", rendered.Data, Token);
        var id = video.Assets[^1].Id;
        await editor.ApplyAsync(p.Id, new CreatorEdit(Timeline: [new(id, 500, StartMs: 200)]), video.Version, Token);
        var trimmed = await editor.ExportAsync(p.Id, CreatorExportFormat.Video, Token);
        Assert.True(trimmed.Data.AsSpan(4, 4).SequenceEqual("ftyp"u8));
        await editor.ApplyAsync(p.Id, new CreatorEdit(Timeline: [new(id, 1000, StartMs: 2000)]), cancellationToken: Token);
        await Assert.ThrowsAsync<ArgumentException>(() => editor.ExportAsync(p.Id, CreatorExportFormat.Video, Token));
    }
}
