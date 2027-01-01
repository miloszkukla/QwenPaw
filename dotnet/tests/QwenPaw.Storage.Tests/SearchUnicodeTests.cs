using System.Globalization;
using System.Text;
using QwenPaw.Core;

namespace QwenPaw.Storage.Tests;

public sealed partial class MessageSearchTests
{
    [Theory]
    [InlineData("ПрИвЕт", "привет")]
    [InlineData("世界", "世界")]
    [InlineData("δοκιμή", "ΔΟΚΙΜΉ")]
    [InlineData("👩🏽‍🚀", "👩🏽‍🚀")]
    [InlineData("e\u0301", "E\u0301")]
    [InlineData("𐐀", "𐐨")]
    [InlineData("100%_literal", "100%_literal")]
    [InlineData("a\u0000b", "a\u0000b")]
    public async Task UnicodeMatchesUseUtf16OffsetsInTheRenderedSnippet(string value, string query)
    {
        const string prefix = "⚓ 问答 🧑‍💻 ";
        string content = prefix + value + " 末尾";
        Append(content);
        var page = await _store.SearchMessagesAsync("main", query, cancellationToken: Token);

        var hit = Assert.Single(page.Hits);
        Assert.Equal(content, hit.Snippet);
        Assert.Equal(prefix.Length, hit.MatchStart);
        Assert.Equal(value.Length, hit.MatchLength);
        Assert.Equal(value, hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
    }

    [Theory]
    [InlineData("👨‍👩‍👧‍👦")]
    [InlineData("🇵🇱")]
    [InlineData("👩🏽‍🚀")]
    [InlineData("e\u0301\u0327")]
    [InlineData("🔎")]
    [InlineData("\r\n")]
    public async Task SnippetEdgesNeverSplitTextElements(string element)
    {
        const string needle = "N42";
        for (int i = 0; i < 16; i++)
        {
            string left = string.Concat(Enumerable.Repeat(element, 128)) + new string('x', i);
            string right = new string('y', i) + string.Concat(Enumerable.Repeat(element, 128));
            Append(left + needle + right);
        }
        var result = await _store.SearchMessagesAsync("main", needle, cancellationToken: Token);
        Assert.Equal(16, result.Hits.Count);
        foreach (var hit in result.Hits)
        {
            Assert.StartsWith("…", hit.Snippet);
            Assert.EndsWith("…", hit.Snippet);
            Assert.True(hit.Snippet.Length <= 170);
            Assert.Equal(needle, hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
            string left = hit.Snippet[1..hit.MatchStart].TrimEnd('x');
            string right = hit.Snippet[(hit.MatchStart + hit.MatchLength)..^1].TrimStart('y');
            Assert.True(left.Length > 0 && right.Length > 0);
            Assert.Equal("", left.Replace(element, ""));
            Assert.Equal("", right.Replace(element, ""));
            Assert.Contains(hit.MatchStart, StringInfo.ParseCombiningCharacters(hit.Snippet));
        }
    }

    [Fact]
    public async Task FirstAndLastMatchesHaveOnlyTheNecessaryEllipsis()
    {
        Append("needle" + new string('x', 500));
        Append(new string('x', 500) + "needle");
        var page = await _store.SearchMessagesAsync("main", "needle", cancellationToken: Token);
        Assert.Equal(2, page.Hits.Count);
        Assert.StartsWith("…", page.Hits[0].Snippet);
        Assert.EndsWith("needle", page.Hits[0].Snippet);
        Assert.StartsWith("needle", page.Hits[1].Snippet);
        Assert.EndsWith("…", page.Hits[1].Snippet);
        Assert.Equal(0, page.Hits[1].MatchStart);
    }

    [Fact]
    public async Task LargeQueryFitsInAClippedPreview()
    {
        string query = string.Concat(Enumerable.Repeat("😀", 128));
        Append(new string('x', 2000) + query + new string('y', 2000));
        var page = await _store.SearchMessagesAsync("main", query, cancellationToken: Token);
        var hit = Assert.Single(page.Hits);

        Assert.Equal(query, hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
        Assert.True(hit.Snippet.Length <= 282);
    }

    [Fact]
    public async Task PathologicalCombiningSequenceCannotExpandThePreviewWithoutBound()
    {
        Append("a" + new string('\u0301', 100_000) + " tail");
        var result = await _store.SearchMessagesAsync("main", "a", cancellationToken: Token);
        var hit = Assert.Single(result.Hits);
        Assert.Equal("a", hit.Snippet.Substring(hit.MatchStart, hit.MatchLength));
        Assert.True(hit.Snippet.Length <= 170);
        _ = new UTF8Encoding(false, true).GetBytes(hit.Snippet);
    }

    [Fact]
    public async Task BadCursorsInvalidUtf16AndOversizedInputsAreRejected()
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _store.SearchMessagesAsync("main", "abc", limit: 0, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _store.SearchMessagesAsync("main", "abc", limit: 101, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _store.SearchMessagesAsync("main", "abc", before: 0, cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            _store.SearchMessagesAsync("main", new string('a', 257), cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _store.SearchMessagesAsync("main", "\ud800", cancellationToken: Token));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            _store.SearchMessagesAsync("main", "abc", chatId: " ", cancellationToken: Token));
    }
}
