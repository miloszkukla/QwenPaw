using K = QwenPaw.Desktop.CodeToken;

namespace QwenPaw.Desktop.Tests;

public sealed class CodeSyntaxTests
{
    private static void Expect(string language, string source, params (CodeToken Kind, string Text)[] expected)
    {
        var spans = CodeSyntax.Highlight(language, source);
        CheckSpans(source, spans);
        Assert.Equal(expected, spans.Select(s => (s.Kind, source.Substring(s.Start, s.Length))).ToArray());
    }

    private static void CheckSpans(string source, IReadOnlyList<CodeSpan> spans)
    {
        Assert.InRange(spans.Count, 0, 600);
        int previous = 0;
        foreach (var span in spans)
        {
            Assert.InRange(span.Start, previous, source.Length - 1);
            Assert.InRange(span.Length, 1, source.Length - span.Start);
            Assert.False(BisectsUnit(span.Start));
            previous = span.Start + span.Length;
            Assert.False(BisectsUnit(previous));
        }

        bool BisectsUnit(int boundary) => boundary > 0 && boundary < source.Length &&
            (char.IsSurrogatePair(source, boundary - 1) || source[boundary - 1] == '\r' && source[boundary] == '\n');
    }

    [Fact]
    public void CSharpProtectsQuotedCodeAndBothCommentStyles()
    {
        Expect("csharp", "public class Box { string s = \"a\\\"//true\"; /* null\n42 */ return 0x2F; } // end\r\n",
            (K.Keyword, "public"), (K.Keyword, "class"), (K.Type, "Box"), (K.Type, "string"), (K.String, "\"a\\\"//true\""),
            (K.Comment, "/* null\n42 */"), (K.Keyword, "return"), (K.Number, "0x2F"), (K.Comment, "// end"));
        Expect("csharp", "var @class = @\"a\"\"b\" + $\"{x}\" + 'c';",
            (K.Keyword, "var"), (K.String, "@\"a\"\"b\""), (K.String, "$\"{x}\""), (K.String, "'c'"));
        Expect("csharp", "$@\"a\nb\" @ $ @ $ \"\"\"raw\n// body\"\"\"",
            (K.String, "$@\"a\nb\""), (K.String, "\"\"\"raw\n// body\"\"\""));
    }

    [Fact]
    public void JavaScriptTemplatesAndTypeScriptDeclarations()
    {
        Expect("javascript", "const f = (x) => ({name: `Hi ${x}\n//`, ok: true}); // note",
            (K.Keyword, "const"), (K.Property, "name"), (K.String, "`Hi ${x}\n//`"), (K.Property, "ok"),
            (K.Keyword, "true"), (K.Comment, "// note"));
        Expect("typescript", "interface Item { readonly label: string; count: number } /* optional */",
            (K.Keyword, "interface"), (K.Type, "Item"), (K.Keyword, "readonly"), (K.Property, "label"),
            (K.Type, "string"), (K.Property, "count"), (K.Type, "number"), (K.Comment, "/* optional */"));
        Expect("javascript", "string number $let iffy a1 12n 'it\\'s'", (K.Number, "12n"), (K.String, "'it\\'s'"));
    }

    [Fact]
    public void PythonIncludesPrefixesAndTripleQuotedStrings()
    {
        Expect("python", "def read(x: str):\n  # raw\n  return f'''first\n{x} # inside'''",
            (K.Keyword, "def"), (K.Type, "str"), (K.Comment, "# raw"), (K.Keyword, "return"),
            (K.String, "f'''first\n{x} # inside'''"));
        Expect("python", "r'raw\\'quote' \"\"\"a\n# b\"\"\" False 1_000.25e-3",
            (K.String, "r'raw\\'quote'"), (K.String, "\"\"\"a\n# b\"\"\""), (K.Keyword, "False"), (K.Number, "1_000.25e-3"));
    }

    [Fact]
    public void JsonSeparatesEscapedKeysValuesAndLiterals()
    {
        Expect("json", "{\"a\\\"b\" \r\n : \"//foo\", \"list\":[-1.25E+7, true, false, null]}",
            (K.Property, "\"a\\\"b\""), (K.String, "\"//foo\""), (K.Property, "\"list\""), (K.Number, "-1.25E+7"),
            (K.Keyword, "true"), (K.Keyword, "false"), (K.Keyword, "null"));
        Expect("json", "TRUE plain 'single' /**/ // -- #");
    }

    [Fact]
    public void SqlIgnoresCaseAndKeepsDoubledDelimitersTogether()
    {
        Expect("sql", "sElEcT [a]]b], \"column\", 'O''Brien' FrOm foo -- update\nWHERE id = 42 /* x */",
            (K.Keyword, "sElEcT"), (K.Property, "[a]]b]"), (K.Property, "\"column\""), (K.String, "'O''Brien'"),
            (K.Keyword, "FrOm"), (K.Comment, "-- update"), (K.Keyword, "WHERE"), (K.Number, "42"), (K.Comment, "/* x */"));
        Expect("sql", "CREATE TABLE t (key INTEGER);", (K.Keyword, "CREATE"), (K.Keyword, "TABLE"),
            (K.Keyword, "key"), (K.Type, "INTEGER"));
    }

    [Fact]
    public void BashDistinguishesCommentStartsFromLiteralHashes()
    {
        Expect("bash", "#!/bin/bash\nexport mode='a#b'\necho \"$mode\" $mode x#tag \\#tag # end",
            (K.Comment, "#!/bin/bash"), (K.Keyword, "export"), (K.Property, "mode"), (K.String, "'a#b'"),
            (K.Keyword, "echo"), (K.String, "\"$mode\""), (K.Property, "$mode"), (K.Comment, "# end"));
    }

    [Fact]
    public void DiffSpansExcludeLineBreaksAndIgnoreContext()
    {
        Expect("diff", "--- old\r\n+++ new\r\n@@ -1 +1 @@\n-✓\r+😀\n context\n +unchanged\n+",
            (K.Removed, "--- old"), (K.Added, "+++ new"), (K.Keyword, "@@ -1 +1 @@"), (K.Removed, "-✓"),
            (K.Added, "+😀"), (K.Added, "+"));
    }

    [Fact]
    public void MarkupHandlesNamesAttributesCommentsAndText()
    {
        Expect("xml", "<ns:item a-b=\"1>2\"><![CDATA[<fake/>]]><!--<skip/>--></ns:item>",
            (K.Type, "ns:item"), (K.Property, "a-b"), (K.String, "\"1>2\""), (K.String, "<![CDATA[<fake/>]]>"),
            (K.Comment, "<!--<skip/>-->"), (K.Type, "ns:item"));
        Expect("html", "<p lang=en hidden title='yes'> 2 < 3 and true </p><br/>",
            (K.Type, "p"), (K.Property, "lang"), (K.String, "en"), (K.Property, "hidden"), (K.Property, "title"),
            (K.String, "'yes'"), (K.Type, "p"), (K.Type, "br"));
    }

    [Theory]
    [InlineData("javascript")]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("csharp")]
    [InlineData("json")]
    public void EscapedWindowsNewlineNeverSplitsTwoTextRuns(string language)
    {
        Expect(language, "\"left\\\r\nright\"", (K.String, "\"left\\\r\nright\""));
        Expect(language, "\"end\\\r\n", (K.String, "\"end\\\r\n"));
        Expect(language, "\"end\r\n", (K.String, "\"end"));
    }

    [Fact]
    public void UnfinishedTokensStayInsideTheSource()
    {
        Expect("javascript", "let x = 'unfinished\nreturn /*open", (K.Keyword, "let"), (K.String, "'unfinished"),
            (K.Keyword, "return"), (K.Comment, "/*open"));
        Expect("python", "'''unfinished\n# still here", (K.String, "'''unfinished\n# still here"));
        Expect("json", "\"slash\\", (K.String, "\"slash\\"));
        Expect("xml", "<x y='", (K.Type, "x"), (K.Property, "y"), (K.String, "'"));
        Expect("html", "<!--", (K.Comment, "<!--"));
        Expect("html", "<x y=/>", (K.Type, "x"), (K.Property, "y"));
        Expect("csharp", "1e+ 0x", (K.Number, "1"), (K.Number, "0"));
    }

    [Fact]
    public void SupplementaryLettersRemainPartOfIdentifiers()
    {
        Expect("csharp", "if\U00010428 \U00010428if \U00010400Name if", (K.Type, "\U00010400Name"), (K.Keyword, "if"));
        Expect("xml", "<\U00010400:a \U00010400b=\"x\"/>",
            (K.Type, "\U00010400:a"), (K.Property, "\U00010400b"), (K.String, "\"x\""));
        Expect("bash", "echo ${name} ${2}", (K.Keyword, "echo"), (K.Property, "${name}"), (K.Property, "${2}"));
    }

    [Fact]
    public void NumericRadicesAndSuffixesAreLanguageAware()
    {
        Expect("csharp", "0xFFuL 42Lu 0b0101_1001U .25m", (K.Number, "0xFFuL"), (K.Number, "42Lu"),
            (K.Number, "0b0101_1001U"), (K.Number, ".25m"));
        Expect("python", "0o77 3.14j 0b11bad", (K.Number, "0o77"), (K.Number, "3.14j"), (K.Number, "0b11"));
        Expect("javascript", "0b101n 1_000 9e+2", (K.Number, "0b101n"), (K.Number, "1_000"), (K.Number, "9e+2"));
    }

    [Fact]
    public void OffsetsCountUtf16UnitsAndRespectIdentifierBoundaries()
    {
        const string source = "😀 if if́ if文 λif if_2 \"😀\"";
        var spans = CodeSyntax.Highlight("csharp", source);
        Assert.Equal(new CodeSpan(3, 2, K.Keyword), spans[0]);
        Assert.Equal(new CodeSpan(source.Length - 4, 4, K.String), spans[1]);
        Assert.Equal(2, spans.Count);
        Expect("json", "{\"𝒳\":\"雪☃️😀\"}", (K.Property, "\"𝒳\""), (K.String, "\"雪☃️😀\""));
    }

    [Theory]
    [InlineData("")]
    [InlineData("CSharp")]
    [InlineData("cs")]
    [InlineData("plain")]
    [InlineData("html extra")]
    public void UnknownOrUnnormalizedLanguagesStayPlain(string language) =>
        Assert.Empty(CodeSyntax.Highlight(language, "if true 12 \"name\" // # <x>"));

    [Fact]
    public void LengthLimitIsInclusiveInUtf16Units()
    {
        string source = new string(' ', 16_380) + "😀if";
        Assert.Equal(new CodeSpan(16_382, 2, K.Keyword), Assert.Single(CodeSyntax.Highlight("csharp", source)));
        Assert.Empty(CodeSyntax.Highlight("csharp", source + " "));
        Assert.Empty(CodeSyntax.Highlight("xml", ""));
    }

    [Theory]
    [InlineData("csharp", "if ")]
    [InlineData("json", "0 ")]
    [InlineData("html", "<br>")]
    [InlineData("diff", "+\n")]
    public void SpanOverflowDiscardsAllColoring(string language, string token)
    {
        string source = string.Concat(Enumerable.Repeat(token, 600));
        var spans = CodeSyntax.Highlight(language, source + "  ");
        CheckSpans(source, spans);
        Assert.Equal(600, spans.Count);
        Assert.Empty(CodeSyntax.Highlight(language, source + token));
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("javascript")]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("json")]
    [InlineData("bash")]
    [InlineData("sql")]
    [InlineData("xml")]
    [InlineData("html")]
    [InlineData("diff")]
    public void AdversarialInputAlwaysReturnsOrderedDisjointBoundedSpans(string language)
    {
        const string punctuation = "'\"`\\/$*[]{}#--.=&:<>_ 00\n\r\0";
        var random = new Random(91);
        for (int i = 0; i < 40; i++)
        {
            var source = string.Concat(Enumerable.Range(0, 320)
                .Select(_ => random.Next(12) == 0 ? "😀" : punctuation[random.Next(punctuation.Length)].ToString()));
            CheckSpans(source, CodeSyntax.Highlight(language, source));
        }
        foreach (var c in punctuation)
        {
            var source = new string(c, 16_384);
            CheckSpans(source, CodeSyntax.Highlight(language, source));
        }
    }
}
