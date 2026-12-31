using System.Buffers.Binary;
using System.Text;

namespace QwenPaw.MediaTools.Tests;

public sealed class FormatTests : MediaFixture
{
    [Theory]
    [InlineData(Image, "png")]
    [InlineData(Image, "jpg")]
    [InlineData(Image, "gif")]
    [InlineData(Image, "webp")]
    [InlineData(Audio, "wav")]
    [InlineData(Video, "mp4")]
    public async Task TruncatedMediaIsRejectedForBothViewingAndDelivery(string tool, string extension)
    {
        byte[] source = Fixture(extension);
        string name = "damaged." + extension;
        foreach (int length in new[] { 1, 8, 24, source.Length / 2, source.Length - 1 })
        {
            await Save(name, source[..length]);
            Assert.True((await Invoke(tool, name)).IsError);
            Assert.True((await Invoke(Send, name)).IsError);
        }
        Assert.Empty(Delivered);
    }

    [Theory]
    [InlineData(Image, "mp4", "png")]
    [InlineData(Image, "png", "jpg")]
    [InlineData(Image, "gif", "webp")]
    [InlineData(Image, "wav", "bmp")]
    [InlineData(Audio, "png", "wav")]
    [InlineData(Video, "jpg", "mp4")]
    [InlineData(Video, "mp4", "webm")]
    [InlineData(Audio, "mp4", "m4a")]
    public async Task AnExtensionDoesNotAuthorizeDifferentContent(string tool, string source, string extension)
    {
        string name = "renamed." + extension;
        await Save(name, Fixture(source));
        Assert.True((await Invoke(tool, name)).IsError);
        Assert.True((await Invoke(Send, name)).IsError);
        Assert.Empty(Delivered);
    }

    [Theory]
    [InlineData(Audio, "png")]
    [InlineData(Image, "wav")]
    [InlineData(Video, "png")]
    [InlineData(Audio, "mp4")]
    [InlineData(Image, "mp4")]
    [InlineData(Video, "wav")]
    public async Task ViewsAcceptOnlyTheirOwnModality(string tool, string extension)
    {
        int calls = 0;
        var service = new MediaToolService(Files, Deliver, (_, _, _) => Task.FromResult((++calls).ToString()));
        string name = "other." + extension;
        await Save(name, Fixture(extension));
        var result = await Invoke(tool, name, service);
        Assert.True(result.IsError);
        Assert.Null(result.Attachments);
        Assert.Empty(Delivered);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(Audio, "mp3", "49443303000000000000")]
    [InlineData(Audio, "mp3", "FFFB90640000")]
    [InlineData(Audio, "ogg", "4F676753000200000000")]
    [InlineData(Audio, "opus", "4F676753000200000000")]
    [InlineData(Audio, "flac", "664C614380000022")]
    [InlineData(Video, "webm", "1A45DFA39F4282847765626D")]
    [InlineData(Video, "mkv", "1A45DFA3FF")]
    [InlineData(Video, "mov", "00000018667479707174202000000200")]
    [InlineData(Image, "bmp", "424D36000000")]
    [InlineData(Image, "webp", "5249464612000000574542505650384CFFFFFFFF2F0000000000")]
    public async Task SignaturesWithoutValidContainerDataAreRejected(string tool, string extension, string fragment)
    {
        string name = "invalid." + extension;
        await Save(name, Convert.FromHexString(fragment));
        Assert.True((await Invoke(tool, name)).IsError);
        Assert.True((await Invoke(Send, name)).IsError);
        Assert.Empty(Delivered);
    }

    [Theory]
    [InlineData("dref")]
    [InlineData("stco")]
    [InlineData("stsz")]
    [InlineData("stsc")]
    [InlineData("avc1")]
    [InlineData("mvhd")]
    [InlineData("mdat")]
    public async Task VideoCannotReferenceExternalDataOrUnboundedSamples(string box)
    {
        var bytes = Fixture("mp4");
        int location = box == "avc1" ? bytes.AsSpan().LastIndexOf("avc1"u8) :
            bytes.AsSpan().IndexOf(Encoding.ASCII.GetBytes(box));
        Assert.True(location >= 4);
        switch (box)
        {
            case "dref":
                int url = bytes.AsSpan().IndexOf("url "u8);
                Assert.True(url > location);
                bytes[url + 7] = 0;
                break;
            case "stco": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(location + 12), 2); break;
            case "stsc": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(location + 16), 0); break;
            case "stsz": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(location + 12), int.MaxValue); break;
            case "avc1": BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(location + 28), 65535); break;
            case "mvhd": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(location + 16), 0); break;
            case "mdat": BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(location - 4), int.MaxValue); break;
        }
        await Save("video.mp4", bytes);
        Assert.True((await Invoke(Video, "video.mp4")).IsError);
        Assert.True((await Invoke(Send, "video.mp4")).IsError);
        Assert.Empty(Delivered);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(16)]
    [InlineData(20)]
    [InlineData(22)]
    [InlineData(24)]
    [InlineData(28)]
    [InlineData(32)]
    [InlineData(34)]
    [InlineData(40)]
    public async Task WavHeaderAndSampleSizeMustAgree(int offset)
    {
        byte[] data = Fixture("wav");
        data[offset] = 255;
        await Save("track.wav", data);
        Assert.True((await Invoke(Audio, "track.wav")).IsError);
    }

    [Fact]
    public async Task ImageDimensionsAndPngChecksumsAreBounded()
    {
        var png = Fixture("png");
        png[51] ^= 0x80;
        await Save("image.png", png);
        Assert.True((await Invoke(Image, "image.png")).IsError);
        var gif = Fixture("gif");
        BinaryPrimitives.WriteUInt16LittleEndian(gif.AsSpan(6), 32000);
        await Save("image.gif", gif);
        Assert.True((await Invoke(Image, "image.gif")).IsError);
        var jpeg = Fixture("jpg");
        int frame = jpeg.AsSpan().IndexOf(new byte[] { 255, 192 });
        if (frame == -1) frame = jpeg.AsSpan().IndexOf(new byte[] { 255, 194 });
        Assert.True(frame >= 0);
        BinaryPrimitives.WriteUInt16BigEndian(jpeg.AsSpan(frame + 5), ushort.MaxValue);
        await Save("image.jpg", jpeg);
        Assert.True((await Invoke(Image, "image.jpg")).IsError);
    }

    [Fact]
    public async Task JsonMetadataAndArrayBudgetsCannotBeAmplifiedByLongKeys()
    {
        string longKey = "{\"" + new string('x', 5000) + "\":[1,2,3]}";
        await Save("long.json", Encoding.UTF8.GetBytes(longKey));
        await Save("many.json", Encoding.UTF8.GetBytes("[" + string.Join(',', Enumerable.Repeat(1, 32769)) + "]"));
        Assert.True((await Invoke(Send, "long.json")).IsError);
        Assert.True((await Invoke(Send, "many.json")).IsError);
        Assert.Empty(Delivered);
    }
}
