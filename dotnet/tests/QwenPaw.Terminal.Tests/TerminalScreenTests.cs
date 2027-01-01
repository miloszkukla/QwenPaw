using System.Text;

namespace QwenPaw.Terminal.Tests;

public sealed class TerminalScreenTests
{
    private static ScreenFrame Render(string input, int rows = 4, int columns = 20)
    {
        var screen = new TerminalScreen(rows, columns);
        screen.Feed(input);
        return screen.Snapshot();
    }

    [Fact]
    public void EmptyAndCarriageReturnUpdatesHaveExactUtf16Carets()
    {
        var screen = new TerminalScreen(5, 20);
        Assert.Equal(new ScreenFrame("", 0, true, false, false), screen.Snapshot());
        screen.Feed("Downloading 10%\rDone\e[K");
        Assert.Equal(new ScreenFrame("Done", 4, true, false, false), screen.Snapshot());
        screen.Feed("\r\nabc\b!\tT");
        Assert.Equal("Done\nab!     T", screen.Snapshot().Text);
        screen.Feed("\e[2;2H");
        Assert.Equal(6, screen.Snapshot().Caret);
        screen.Feed("\e[A\e[2CX");
        Assert.Equal("DonX\nab!     T", screen.Snapshot().Text);
    }

    [Theory]
    [InlineData("abcd\r\e[C\e[2X", "a  d")]
    [InlineData("abcd\e[2D\e[1K", "   d")]
    [InlineData("abcd\e[2D\e[K", "ab")]
    [InlineData("abcd\r\e[2K", "")]
    [InlineData("abcd\r\e[C\e[2P", "ad")]
    [InlineData("abcd\r\e[C\e[2@Z", "aZ bcd")]
    [InlineData("abcd\r\e[C\e[4hYZ\e[4l!", "aYZ!cd")]
    [InlineData("a\r\nb\r\nc\e[2;1H\e[J", "a\n")]
    [InlineData("a\r\nb\r\nc\e[2;1H\e[1J", "\n\nc")]
    [InlineData("a\r\nb\r\nc\e[2J\e[H", "")]
    [InlineData("a\r\nb\r\nc\e[2;1H\e[L", "a\n\nb\nc")]
    [InlineData("a\r\nb\r\nc\e[2;1H\e[M", "a\nc")]
    [InlineData("xy\n!", "xy\n  !")]
    [InlineData("\e[20hxy\n!", "xy\n!")]
    [InlineData("xy\eE!", "xy\n!")]
    [InlineData("a\tb\e[ZX", "a       X")]
    public void CommonEditingControlsOperateOnCells(string input, string expected) =>
        Assert.Equal(expected, Render(input).Text);

    [Fact]
    public void WrapWaitsForTheNextPrintableCharacterAndPreservesMargins()
    {
        var screen = new TerminalScreen(2, 4);
        screen.Feed("ABCD\e[31m");
        Assert.Equal(new ScreenFrame("ABCD", 4, true, false, false), screen.Snapshot());
        screen.Feed("EFGH\r!\e[K");
        Assert.Equal("ABCD\n!", screen.Snapshot().Text);
        screen.Feed("\e[?7l123456");
        Assert.Equal("ABCD\n!126", screen.Snapshot().Text);
    }

    [Fact]
    public void CursorSaveRestoreAndTabsRespectTheViewport()
    {
        Assert.Equal("aZ\n  X", Render("a\e7\e[2;3HX\e8Z").Text);
        Assert.Equal("aZ\n  X", Render("a\e[s\e[3G\e[2dX\e[uZ").Text);
        Assert.Equal("A\n B\n    C", Render("A\e[1E\e[CB\e[999;999HC", 3, 5).Text);
        Assert.Equal("X\n  B", Render("\e[2;3HB\e[999FX").Text);
        Assert.Equal(" X", Render("\e[1;2HX").Text);
        Assert.Equal("        X", Render("\e[IX").Text);
    }

    [Fact]
    public void ScrollRegionAndOriginModeKeepUnrelatedLinesInPlace()
    {
        var screen = new TerminalScreen(4, 8);
        screen.Feed("A\r\nB\r\nC\r\nD\e[2;3r\e[?6h\e[2;1H\eD");
        Assert.Equal("A\nC\n\nD", screen.Snapshot().Text);
        screen.Feed("\e[H\eM!");
        Assert.Equal("A\n!\nC\nD", screen.Snapshot().Text);
        screen.Feed("\e[S");
        Assert.Equal("A\nC\n\nD", screen.Snapshot().Text);
        screen.Feed("\e[T");
        Assert.Equal("A\n \nC\nD", screen.Snapshot().Text);
        screen.Feed("\e[?6l\e[rX");
        Assert.Equal("X\n\nC\nD", screen.Snapshot().Text);
    }

    [Fact]
    public void ErasingScrollbackIsIndependentFromClearingTheDisplay()
    {
        var screen = new TerminalScreen(2, 8);
        screen.Feed("one\r\ntwo\r\nthree");
        Assert.Equal("one\ntwo\nthree", screen.Snapshot().Text);
        screen.Feed("\e[3J");
        Assert.Equal("two\nthree", screen.Snapshot().Text);
        screen.Feed("\r\nfour\e[2J\e[H");
        Assert.Equal("two\n", screen.Snapshot().Text);
        screen.Clear();
        Assert.Equal("", screen.Snapshot().Text);
    }

    [Theory]
    [InlineData(47)]
    [InlineData(1047)]
    [InlineData(1049)]
    public void AlternateScreenIsIsolatedFromPrimaryHistoryAndCaret(int mode)
    {
        var screen = new TerminalScreen(2, 8);
        screen.Feed("one\r\ntwo\r\nthree\e[D");
        var before = screen.Snapshot();
        screen.Feed($"\e[?{mode}hA\r\nB\r\nC");
        Assert.Equal("B\nC", screen.Snapshot().Text);
        screen.Feed($"\e[3J\e[?{mode}l");
        Assert.Equal(before, screen.Snapshot());
        screen.Feed("!");
        Assert.Equal("one\ntwo\nthre!", screen.Snapshot().Text);
    }

    [Fact]
    public void SplitControlsAndInputModesRemainStableAcrossEveryChunkBoundary()
    {
        const string input = "α\e[31mA\e[0m\e[?2004;1h\e[?25l\e]0;title\e\\\ePgraphic\e\\😀\u0301";
        var expected = new ScreenFrame("αA😀\u0301", 5, false, true, true);
        for (int i = 0; i <= input.Length; i++)
        {
            var screen = new TerminalScreen(4, 20);
            screen.Feed(input[..i]);
            _ = screen.Snapshot();
            screen.Feed(input[i..]);
            Assert.Equal(expected, screen.Snapshot());
            screen.Feed("\e[?25h\e[?2004;1l");
            Assert.Equal(expected with { CursorVisible = true, BracketedPaste = false, ApplicationCursor = false },
                screen.Snapshot());
            screen.Feed("\e[?1049h\e[?1;2004h\e[?25l\ec");
            Assert.Equal(new ScreenFrame("", 0, true, false, false), screen.Snapshot());
        }
    }

    [Theory]
    [InlineData("\e]52;c;payload\a")]
    [InlineData("\e]0;title\e\\")]
    [InlineData("\e]8;;https://example.invalid\e\\\e]8;;\e\\")]
    [InlineData("\eP1;2qimage\a\e[?2004h\e\\")]
    [InlineData("\e_cmd\e\\\eXmessage\e\\\e^privacy\e\\")]
    [InlineData("\u0090data\u009c\u009dtitle\a\u009fmore\u009c")]
    [InlineData("\e(0\e(B\e[6n\e[?1$p\e[38:2:0:1:2m\e[>1c")]
    [InlineData("\0\a\u007f\u202e\u2028\u2029\u2066")]
    public void ControlStringsAndUnsupportedSequencesAreInertEvenOneCharacterAtATime(string input)
    {
        var screen = new TerminalScreen(3, 16);
        screen.Feed("L");
        foreach (char ch in input) screen.Feed(ch.ToString());
        screen.Feed("R");
        Assert.Equal(new ScreenFrame("LR", 2, true, false, false), screen.Snapshot());
    }

    [Fact]
    public void UnterminatedOversizePayloadCannotLeakAfterClearOrResize()
    {
        var screen = new TerminalScreen(4, 20);
        screen.Feed("before\e]52;c;" + new string('x', 400000));
        Assert.Equal("before", screen.Snapshot().Text);
        screen.Clear();
        screen.Resize(2, 8);
        screen.Feed("hidden\e[?1h\e");
        Assert.Equal("", screen.Snapshot().Text);
        screen.Feed("\\after");
        Assert.Equal(new ScreenFrame("after", 5, true, false, false), screen.Snapshot());
        screen.Feed("\e[" + new string('9', 60000) + "A\e[?" + new string(';', 3000) + "2004h!");
        Assert.Equal(new ScreenFrame("after!", 6, true, false, false), screen.Snapshot());
    }

    [Fact]
    public void WideGlyphsAndCombiningMarksNeverLeaveHalfAScalarOrOrphanCell()
    {
        Assert.Equal("a Xb", Render("a界b\e[3GX").Text);
        Assert.Equal("aX b", Render("a界b\e[2GX").Text);
        Assert.Equal("a界\nZ", Render("a界Z", 2, 3).Text);
        Assert.Equal("a\n界", Render("a界", 2, 2).Text);
        Assert.Equal("aXb", Render("ae\u0301b\e[2GX").Text);
        Assert.Equal("a  b", Render("a界b\e[3G\e[X").Text);
        Assert.Equal("a b", Render("a界b\e[3G\e[2@b\e[K").Text);
        Assert.Equal("a\ufffdb\ufffd", Render("a\ud800b\udc00").Text);
        Assert.InRange(Render("A" + new string('\u0301', 40000)).Text.Length, 2, 17);
    }

    [Fact]
    public void ResizePreservesTheCurrentRowAndTheInactivePrimaryBuffer()
    {
        var screen = new TerminalScreen(3, 6);
        screen.Feed("ab\r\ncd\r\nef\e[?1049halt");
        screen.Resize(2, 4);
        Assert.Equal("alt", screen.Snapshot().Text);
        screen.Feed("\e[?1049l!");
        Assert.Equal("ab\ncd\nef!", screen.Snapshot().Text);
        screen.Feed("z");
        screen.Resize(4, 10);
        screen.Feed("1");
        Assert.Equal("ab\ncd\nef!z1", screen.Snapshot().Text);
        Assert.Throws<ArgumentOutOfRangeException>(() => screen.Resize(0, 4));
        Assert.Throws<ArgumentOutOfRangeException>(() => new TerminalScreen(1, int.MaxValue));
    }

    [Fact]
    public void EmptyLineFloodAlsoBoundsTheNumberOfLayoutRows()
    {
        var screen = new TerminalScreen(5, 80);
        screen.Feed(new string('\n', 20000) + "still responsive");
        var frame = screen.Snapshot();
        Assert.InRange(frame.Text.Count(c => c == '\n'), 8100, 8192 + 5);
        Assert.EndsWith("still responsive", frame.Text);
    }

    [Fact]
    public void ScrollbackAndFinalFrameAreBoundedAndNeverSplitUtf16Surrogates()
    {
        var screen = new TerminalScreen(4, 80);
        screen.Feed("oldest\r\n");
        var content = new StringBuilder();
        for (int i = 0; i < 5000; i++) content.Append('x', 59).Append("😀\r\n");
        screen.Feed(content.Append("newest").ToString());
        var frame = screen.Snapshot();
        Assert.InRange(frame.Text.Length, 262000, 262144);
        Assert.EndsWith("newest", frame.Text);
        Assert.DoesNotContain("oldest", frame.Text);
        Assert.Equal(frame.Text.Length, frame.Caret);
        Assert.Equal(frame.Text, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(frame.Text)));
    }

    [Fact]
    public void AllC1StringControlsAndEightBitCsiAreParsedWithoutRenderingPayloads()
    {
        const string input = "\u0098abc\u009c\u009eabc\u009c\u009fabc\u009cA\u009b4GB\u009b?25l";
        Assert.Equal(new ScreenFrame("A  B", 4, false, false, false), Render(input));
    }

    [Fact]
    public void MixedChunkSizesProduceTheSameScreenAsOneFeed()
    {
        string[] samples = [
            "a", "界", "◕", "😀", "b\u0301", "\e[?1h", "\e[?1l", "\e[?2004h", "\e[?2004l",
            "\e[?1049h", "\e[?1049l", "\e[K", "\e[2K", "\e[J", "\e[3J", "\e[2J", "\e[3;4H",
            "\t", "\b", "\r", "\n", "\eD", "\eM", "\e[999X", "\e[999P", "\e[999M", "\e[999L",
            "\e[3@", "\e[2P", "\e[2;4r", "\e[r", "\e7", "\e8", "\e[?6h", "\e[?6l", "\e[?7h",
            "\e[?7l", "\e[?25l", "\e[?25h", "\e]0;metadata\a", "\ePpayload\e\\", "\e[?1049l"
        ];
        var random = new Random(231);
        var text = string.Concat(Enumerable.Range(0, 10000).Select(_ => samples[random.Next(samples.Length)])) + "Z";
        foreach (var (rows, cols) in new[] { (1, 1), (2, 3), (6, 8), (20, 80) })
        {
            var screen = new TerminalScreen(rows, cols);
            for (int i = 0; i < text.Length;)
            {
                int count = Math.Min(random.Next(1, 127), text.Length - i);
                screen.Feed(text.Substring(i, count));
                i += count;
            }
            var frame = screen.Snapshot();
            Assert.Equal(Render(text, rows, cols), frame);
            Assert.InRange(frame.Caret, 0, frame.Text.Length);
            Assert.DoesNotContain("payload", frame.Text);
            Assert.DoesNotContain("metadata", frame.Text);
            Assert.DoesNotContain('\e', frame.Text);
        }
    }
}
