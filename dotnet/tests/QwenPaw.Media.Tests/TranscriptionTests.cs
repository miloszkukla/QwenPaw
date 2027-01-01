using QwenPaw.Core;
using static QwenPaw.Media.Tests.ServiceFixture;

namespace QwenPaw.Media.Tests;

public sealed class TranscriptionTests
{
    private static readonly TranscriptionOptions Options = new(Root, "whisper-1", Variable, Language: "EN");

    [Theory]
    [InlineData("audio/webm;codecs=opus", "webm", "audio/webm")]
    [InlineData("audio/x-wav", "wav", "audio/wav")]
    [InlineData("audio/opus", "ogg", "audio/ogg")]
    [InlineData("audio/MPEG", "mp3", "audio/mpeg")]
    [InlineData("audio/flac", "flac", "audio/flac")]
    [InlineData("audio/x-m4a", "m4a", "audio/mp4")]
    [InlineData("audio/aac", "aac", "audio/aac")]
    public async Task SendsSelectedModelWithAnonymousFilenameAndOriginalBytes(string type, string extension, string mime)
    {
        byte[] source = [0, 1, 2, 45, 99, 254, 255];
        var audio = new Attachment("../../private.wav\r\nx-header: no", type, Convert.ToBase64String(source));
        using var fixture = new ServiceFixture(async (request, token) =>
        {
            Assert.Equal(Root + "/v1/audio/transcriptions", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer " + Credential, request.Headers.Authorization?.ToString());
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var fields = form.ToDictionary(p => p.Headers.ContentDisposition!.Name!.Trim('"'));
            Assert.Equal(3, fields.Count);
            Assert.Equal("whisper-1", await fields["model"].ReadAsStringAsync(token));
            Assert.Equal("en", await fields["language"].ReadAsStringAsync(token));
            var file = fields["file"];
            Assert.Equal("voice." + extension, file.Headers.ContentDisposition!.FileName!.Trim('"'));
            Assert.Equal(mime, file.Headers.ContentType!.MediaType);
            Assert.Equal(source, await file.ReadAsByteArrayAsync(token));
            Assert.DoesNotContain("private.wav", await form.ReadAsStringAsync(token));
            return Json("""{"text":"  hello, 世界\n"}""");
        });
        var client = new TranscriptionClient(Options, fixture.Transport);
        Assert.Equal("hello, 世界", await client.TranscribeAsync(audio));
        Assert.Equal(1, fixture.Requests);
    }

    [Fact]
    public async Task WavRecordingRemainsInMemoryAndUsesTheConfiguredTransport()
    {
        byte[] source = new byte[46];
        "RIFF"u8.CopyTo(source);
        "WAVE"u8.CopyTo(source.AsSpan(8));
        source[44] = 15;
        using var fixture = new ServiceFixture(async (request, token) =>
        {
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            var file = Assert.Single(form, item => item.Headers.ContentDisposition!.FileName != null);
            Assert.Equal("audio/wav", file.Headers.ContentType!.MediaType);
            Assert.Equal(source, await file.ReadAsByteArrayAsync(token));
            return Json("""{"text":"  voice note  "}""");
        });
        var client = new TranscriptionClient(Options, fixture.Transport);
        await Assert.ThrowsAsync<MediaException>(() => client.TranscribeWavAsync(new byte[64]));
        await Assert.ThrowsAsync<MediaException>(() => client.TranscribeWavAsync(source[..44]));
        await Assert.ThrowsAsync<MediaException>(() => client.TranscribeWavAsync(new byte[TranscriptionClient.MaximumAudioBytes + 1]));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.TranscribeWavAsync(source, new(true)));
        Assert.Equal(0, fixture.Requests);
        Assert.Equal("voice note", await client.TranscribeWavAsync(source));
        Assert.Equal(1, fixture.Requests);
        Assert.Equal(15, source[44]);
    }

    [Fact]
    public async Task DoesNotSendLanguageOrCredentialsForAutoDetectedAnonymousAudio()
    {
        using var fixture = new ServiceFixture((request, _) =>
        {
            Assert.Equal("http://127.0.0.1:8080/a/v1/audio/transcriptions", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            var form = Assert.IsType<MultipartFormDataContent>(request.Content);
            Assert.Equal(2, form.Count());
            Assert.DoesNotContain(form, part => part.Headers.ContentDisposition!.Name!.Trim('"') == "language");
            return Task.FromResult(Json("""{"text":"yes"}"""));
        });
        var settings = new TranscriptionOptions("http://127.0.0.1:8080/a/v1/audio/transcriptions", "default", Language: "auto");
        var client = new TranscriptionClient(settings, fixture.Transport);
        Assert.Equal("yes", await client.TranscribeAsync(new("a.wav", "audio/wav", "AA==")));
    }

    [Theory]
    [InlineData("image/png", "AA==")]
    [InlineData("audio/wav", "oops!")]
    [InlineData("audio/wav", "")]
    [InlineData("audio/wav", " ")]
    [InlineData("audio/unknown", "AA==")]
    public async Task RejectsInvalidAttachmentsLocally(string mime, string data)
    {
        using var fixture = new ServiceFixture("{}");
        var client = new TranscriptionClient(Options, fixture.Transport);
        await Assert.ThrowsAsync<MediaException>(() => client.TranscribeAsync(new("a.wav", mime, data)));
        Assert.Equal(0, fixture.Requests);
    }

    [Theory]
    [InlineData("""{"text":null}""")]
    [InlineData("""{"text":"  "}""")]
    [InlineData("""{"text":42}""")]
    [InlineData("""{"text":"a\u0000b"}""")]
    [InlineData("""{"text":"private-fixture-key"}""")]
    [InlineData("""{"error":{"message":"private-fixture-key"}}""")]
    [InlineData("""{"text":"good","text":"private-fixture-key"}""")]
    [InlineData("private-fixture-key")]
    public async Task RejectsEmptyConflictingOrSecretResponses(string response)
    {
        using var fixture = new ServiceFixture(response);
        var client = new TranscriptionClient(Options, fixture.Transport);
        var failure = await Assert.ThrowsAsync<MediaException>(() =>
            client.TranscribeAsync(new("a.wav", "audio/wav", "AA==")));
        Assert.DoesNotContain(Credential, failure.ToString());
    }

    [Fact]
    public async Task FileInputIsBoundedAndMustBeExplicit()
    {
        using var fixture = new ServiceFixture("{}");
        var client = new TranscriptionClient(Options, fixture.Transport);
        await Assert.ThrowsAsync<ArgumentException>(() => client.TranscribeFileAsync("local.wav"));
        Assert.Throws<ArgumentException>(() => new TranscriptionClient(Options with { Language = "en--" }));
        var temp = Directory.CreateTempSubdirectory("paw-audio-");
        try
        {
            var path = Path.Combine(temp.FullName, "audio.wav");
            await using (var stream = File.Create(path))
                stream.SetLength(TranscriptionClient.MaximumAudioBytes + 1);
            await Assert.ThrowsAsync<MediaException>(() => client.TranscribeFileAsync(path));
            Assert.Equal(0, fixture.Requests);
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
