using System.Buffers.Binary;
using static QwenPaw.Local.Tests.LibraryFixture;

namespace QwenPaw.Local.Tests;

public sealed class GgufHeaderTests
{
    private static int Parse(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return GgufHeader.Read(stream, default);
    }

    [Theory]
    [InlineData(0, 8, 32)]
    [InlineData(1, 16, 32)]
    [InlineData(2, 32, 18)]
    [InlineData(6, 32, 22)]
    [InlineData(8, 32, 34)]
    [InlineData(10, 256, 84)]
    [InlineData(11, 256, 110)]
    [InlineData(12, 256, 144)]
    [InlineData(13, 256, 176)]
    [InlineData(14, 256, 210)]
    [InlineData(15, 256, 292)]
    [InlineData(16, 256, 66)]
    [InlineData(21, 256, 110)]
    [InlineData(30, 16, 32)]
    [InlineData(35, 256, 66)]
    [InlineData(39, 32, 17)]
    [InlineData(40, 64, 36)]
    public void TensorWidthsAndPayloadAreMeasuredInQuantizationBlocks(int type, int width, int size)
    {
        var bytes = Build(layout: writer => Tensor(writer, "weight", type, 0, width, 2), payload: size * 2);
        Assert.Equal(3, Parse(bytes));
        Assert.Throws<InvalidDataException>(() => Parse(bytes[..^1]));
        Assert.Throws<InvalidDataException>(() => Parse(Build(layout: writer =>
            Tensor(writer, "weight", type, 0, width, 2), payload: size * 2 + 32)));
    }

    [Fact]
    public void MultipleTensorsAndCommonTokenizerMetadataAreHandledWithoutLargeAllocations()
    {
        var bytes = Build(entries: 8, tensors: 2, alignment: 64, metadata: writer =>
        {
            String(writer, "general.type");
            writer.Write(8);
            String(writer, "model");
            String(writer, "general.alignment");
            writer.Write(4);
            writer.Write(64);
            String(writer, "tokenizer.ggml.tokens");
            writer.Write(9);
            writer.Write(8);
            writer.Write(3L);
            String(writer, "");
            String(writer, "alpha");
            String(writer, "汉字");
            String(writer, "tokenizer.ggml.token_type");
            writer.Write(9);
            writer.Write(5);
            writer.Write(3L);
            writer.Write(1);
            writer.Write(1);
            writer.Write(2);
            String(writer, "split.no");
            writer.Write(2);
            writer.Write((ushort)0);
            String(writer, "split.count");
            writer.Write(2);
            writer.Write((ushort)1);
            String(writer, "split.tensors.count");
            writer.Write(5);
            writer.Write(2);
        }, layout: writer =>
        {
            Tensor(writer, "a.weight", 0, 0, 8);
            Tensor(writer, "b.weight", 12, 64, 256);
        }, payload: 208);
        Assert.Equal(3, Parse(bytes));
    }

    [Fact]
    public void RejectsBadMagicVersionAndImpossibleCounts()
    {
        foreach (var version in new[] { -1, 0, 1, 4, int.MaxValue })
            Assert.Throws<InvalidDataException>(() => Parse(Build(version)));
        foreach (int offset in new[] { 8, 16, 24 })
        {
            foreach (long value in new[] { 0L, -1, long.MaxValue, 262145 })
            {
                var bytes = Build();
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(offset), value);
                Assert.Throws<InvalidDataException>(() => Parse(bytes));
            }
        }
        var bad = Build();
        bad[0] = 0;
        Assert.Throws<InvalidDataException>(() => Parse(bad));
        var noArchitecture = Build();
        noArchitecture[32] = (byte)'x';
        Assert.Throws<InvalidDataException>(() => Parse(noArchitecture));
        var badUtf8 = Build();
        badUtf8[32] = 255;
        Assert.Throws<InvalidDataException>(() => Parse(badUtf8));
    }

    [Fact]
    public void EveryTruncatedPrefixFailsBeforeTheFileIsTrusted()
    {
        byte[] valid = Build();
        for (int length = 0; length < valid.Length; length++)
            Assert.Throws<InvalidDataException>(() => Parse(valid[..length]));
    }

    [Theory]
    [InlineData("split.count", 2, 2)]
    [InlineData("split.no", 4, 1)]
    [InlineData("split.tensors.count", 5, 3)]
    [InlineData("split.count", 6, 1)]
    [InlineData("general.alignment", 4, 0)]
    [InlineData("general.alignment", 4, 3)]
    [InlineData("general.alignment", 5, 32)]
    [InlineData("general.alignment", 4, 2097152)]
    [InlineData("general.architecture", 8, 8)]
    [InlineData("bad.type", 13, 1)]
    [InlineData("bad.type", -1, 1)]
    public void SplitFilesDuplicateKeysAndInvalidMetadataAreRejected(string key, int type, int value)
    {
        var bytes = Build(entries: 2, metadata: writer =>
        {
            String(writer, key);
            writer.Write(type);
            if (type == 2) writer.Write((ushort)value);
            else writer.Write(value);
        });
        Assert.Throws<InvalidDataException>(() => Parse(bytes));
    }

    [Theory]
    [InlineData(9, 1)]
    [InlineData(8, -1)]
    [InlineData(8, 4194305)]
    [InlineData(4, 16777217)]
    [InlineData(4, 12345)]
    [InlineData(77, 0)]
    public void RejectsUnknownNestedOrOversizedArrays(int type, long count)
    {
        var bytes = Build(entries: 2, metadata: writer =>
        {
            String(writer, "tokens");
            writer.Write(9);
            writer.Write(type);
            writer.Write(count);
        });
        Assert.Throws<InvalidDataException>(() => Parse(bytes));
    }

    [Fact]
    public void WrongArtifactTypeBoundsOffsetsAndDuplicateTensorNamesFail()
    {
        Assert.Throws<InvalidDataException>(() => Parse(Build(entries: 2, metadata: writer =>
        {
            String(writer, "general.type");
            writer.Write(8);
            String(writer, "adapter");
        })));
        Assert.Throws<InvalidDataException>(() => Parse(Build(tensors: 2, layout: writer =>
        {
            Tensor(writer, "same", 0, 0, 1);
            Tensor(writer, "same", 0, 32, 1);
        }, payload: 64)));
        Action<BinaryWriter>[] invalid =
        [
            writer => Tensor(writer, "", 0, 0, 1),
            writer => Tensor(writer, new string('x', 64), 0, 0, 1),
            writer => Tensor(writer, "x", 0, 1, 1),
            writer => Tensor(writer, "x", 0, long.MaxValue, 1),
            writer => Tensor(writer, "x", 0, 0, -1),
            writer => Tensor(writer, "x", 0, 0, 1, 0),
            writer => Tensor(writer, "x", 0, 0, long.MaxValue, 2),
            writer => Tensor(writer, "x", 0, 0, 1, 1, 1, 1, 1),
            writer => Tensor(writer, "x", 2, 0, 31),
            writer => Tensor(writer, "x", 4, 0, 32),
            writer => Tensor(writer, "x", 1024, 0, 1),
            writer => Tensor(writer, "x", 0, 0)
        ];
        foreach (var layout in invalid)
            Assert.Throws<InvalidDataException>(() => Parse(Build(layout: layout)));
    }
}