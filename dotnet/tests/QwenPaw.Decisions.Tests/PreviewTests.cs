namespace QwenPaw.Decisions.Tests;

public sealed class PreviewTests : DecisionFixture
{
    [Theory]
    [InlineData(0, "")]
    [InlineData(1, "a")]
    [InlineData(2, "ab")]
    [InlineData(3, "\n…\n")]
    [InlineData(4, "a\n…\n")]
    [InlineData(5, "a\n…\nj")]
    [InlineData(6, "ab\n…\nj")]
    [InlineData(10, "abcdefghij")]
    [InlineData(16000, "abcdefghij")]
    public void ApprovedLimitAndDurableContentSufficeToRebuildAProjection(int limit, string expected)
    {
        const string reference = "recall_history(op=\"expand\", seq=42)";
        Assert.Equal(expected + "\n[Compacted output. Recover from: " + reference + "]",
            DecisionClient.Preview("abcdefghij", limit, reference));
    }

    [Fact]
    public void RecoveryRejectsInvalidLimitsAndPointers()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DecisionClient.Preview("text", -1, "ref"));
        Assert.Throws<ArgumentOutOfRangeException>(() => DecisionClient.Preview("text", 16001, "ref"));
        Assert.Throws<ArgumentException>(() => DecisionClient.Preview("text", 10, ""));
        Assert.Throws<ArgumentException>(() => DecisionClient.Preview("text", 10, "ref\nother"));
        Assert.Throws<ArgumentException>(() => DecisionClient.Preview("text", 10, new string('a', 1025)));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(25)]
    [InlineData(300)]
    public async Task RebuiltPreviewEqualsTheSelectedTextExactly(int limit)
    {
        var history = History();
        using var client = new DecisionClient(Enabled with { PreviewChars = limit }, new Model().SendAsync);
        var refs = Refs("a");
        var selected = Assert.Single((await client.SelectAsync(history, refs)).Previews);
        Assert.Equal(selected.Text, DecisionClient.Preview(history[2].Text, limit, refs["a"]));
    }
}
