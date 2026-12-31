using System.Security.Cryptography;
using SkiaSharp;

namespace QwenPaw.Pet.Tests;

public class SnowpawTests
{
    [Fact]
    public void EmbeddedPackageMatchesTheOriginalFileAndContainsEveryPose()
    {
        var pet = PetPackage.LoadSnowpaw();
        Assert.Same(pet, PetPackage.LoadSnowpaw());
        Assert.Equal("snowpaw", pet.Id);
        Assert.Equal("Snowpaw", pet.DisplayName);
        Assert.Contains("snow leopard", pet.Description, StringComparison.Ordinal);
        Assert.Equal("spritesheet.webp", pet.SpriteSheetPath);
        Assert.Equal(1_686_822, pet.SpriteSheetBytes);
        using var first = pet.OpenSpriteSheet();
        using var second = pet.OpenSpriteSheet();
        Assert.False(first.CanWrite);
        Assert.Throws<NotSupportedException>(() => first.WriteByte(0));
        Assert.False(Assert.IsType<MemoryStream>(first).TryGetBuffer(out _));
        Assert.Equal("63F8353EC492A0A903BF511E7F47E9782E847D68A2DF68511BC0E315D40E3239",
            Convert.ToHexString(SHA256.HashData(first)));
        Assert.Equal(0, second.Position);
        using var bitmap = SKBitmap.Decode(second);
        Assert.NotNull(bitmap);
        Assert.Equal(1536, bitmap.Width);
        Assert.Equal(1872, bitmap.Height);
        foreach (var state in Enum.GetValues<PetState>())
        {
            var spec = PetAnimation.GetSpec(state);
            for (var index = 0; index < spec.Frames; index++)
            {
                var cell = PetAnimation.FrameAt(state, TimeSpan.FromMilliseconds(index * spec.FrameMilliseconds));
                var painted = false;
                for (var x = 0; x < cell.Width; x += 8)
                    for (var y = 0; y < cell.Height; y += 8)
                        painted |= bitmap.GetPixel(cell.X + x, cell.Y + y).Alpha > 32;
                Assert.True(painted, $"Missing {state} frame {index}.");
            }
        }
    }

    [Theory]
    [InlineData(PetState.Idle, 0, 6, 280, 480)]
    [InlineData(PetState.RunningRight, 1, 8, 120, 220)]
    [InlineData(PetState.RunningLeft, 2, 8, 120, 220)]
    [InlineData(PetState.Waving, 3, 4, 140, 320)]
    [InlineData(PetState.Jumping, 4, 5, 140, 280)]
    [InlineData(PetState.Failed, 5, 8, 150, 300)]
    [InlineData(PetState.Waiting, 6, 6, 150, 300)]
    [InlineData(PetState.Running, 7, 6, 120, 220)]
    [InlineData(PetState.Review, 8, 6, 150, 320)]
    public void FrameBoundsTimingAndLastHoldMatchTheAtlas(PetState state, int row, int frames, int duration, int last)
    {
        var spec = PetAnimation.GetSpec(state);
        Assert.Equal(new PetAnimationSpec(row, frames, duration, last), spec);
        for (var i = 0; i < frames; i++)
        {
            var start = TimeSpan.FromMilliseconds(i * duration);
            var expected = new PetFrame(i * 192, row * 208, 192, 208, i, i == frames - 1 ? last : duration);
            Assert.Equal(expected, PetAnimation.FrameAt(state, start));
            Assert.Equal(expected with { DelayMilliseconds = 1 },
                PetAnimation.FrameAt(state, start + TimeSpan.FromMilliseconds(expected.DelayMilliseconds - 1)));
            Assert.InRange(expected.X + expected.Width, 1, 1536);
            Assert.InRange(expected.Y + expected.Height, 1, 1872);
        }
        var zero = PetAnimation.FrameAt(state, TimeSpan.Zero);
        Assert.Equal(zero, PetAnimation.FrameAt(state, TimeSpan.FromMilliseconds(spec.CycleMilliseconds * 99)));
        Assert.Equal(zero, PetAnimation.FrameAt(state, TimeSpan.MinValue));
        Assert.Equal(zero with { DelayMilliseconds = 0 }, PetAnimation.FrameAt(state, TimeSpan.MaxValue, true));
    }

    [Theory]
    [InlineData(PetEvent.Received, PetState.Jumping)]
    [InlineData(PetEvent.Running, PetState.Running)]
    [InlineData(PetEvent.FirstToken, PetState.RunningRight)]
    [InlineData(PetEvent.Done, PetState.Waving)]
    [InlineData(PetEvent.ToolDetected, PetState.Running)]
    [InlineData(PetEvent.ToolResult, PetState.Review)]
    [InlineData(PetEvent.Cancelled, PetState.Waiting)]
    [InlineData(PetEvent.Error, PetState.Failed)]
    [InlineData(PetEvent.ApprovalPending, PetState.Review)]
    [InlineData(PetEvent.ApprovalApproved, PetState.Running)]
    [InlineData(PetEvent.ApprovalDenied, PetState.Idle)]
    [InlineData(PetEvent.ApprovalTimedOut, PetState.Failed)]
    [InlineData(PetEvent.ApprovalResolved, PetState.Idle)]
    [InlineData(PetEvent.ApprovalBulkCancel, PetState.Idle)]
    [InlineData(PetEvent.Idle, PetState.Idle)]
    public void EventRowsFollowTheExecutablePluginTable(PetEvent kind, PetState state)
    {
        Assert.Equal(state, PetAnimation.StateFor(kind));
        Assert.Equal(kind == PetEvent.Idle, PetAnimation.Caption(kind).Length == 0);
    }
}
