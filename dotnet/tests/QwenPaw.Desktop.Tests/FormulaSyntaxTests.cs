namespace QwenPaw.Desktop.Tests;

public sealed class FormulaSyntaxTests
{
    private static FormulaText Variable(string text) => new(text, true);
    private static IReadOnlyList<Formula> Row(string source) => Assert.IsType<FormulaRow>(FormulaSyntax.Parse(source)).Parts;

    [Fact]
    public void QuadraticFormulaHasAGroupedNumeratorAndDenominator()
    {
        var row = Row(@"x = \frac{-b \pm \sqrt{b^2 - 4ac}}{2a}");
        Assert.Equal(Variable("x"), row[0]);
        Assert.Equal(new FormulaText("="), row[1]);
        var fraction = Assert.IsType<FormulaFraction>(row[2]);
        var numerator = Assert.IsType<FormulaRow>(fraction.Numerator).Parts;
        Assert.Equal<Formula>([new FormulaText("−"), Variable("b"), new FormulaText("±")], numerator.Take(3));
        var root = Assert.IsType<FormulaRoot>(numerator[3]);
        Assert.Equal<Formula>([
            new FormulaScripts(Variable("b"), null, new FormulaText("2")), new FormulaText("−"),
            new FormulaText("4"), Variable("a"), Variable("c")
        ], Assert.IsType<FormulaRow>(root.Radicand).Parts);
        Assert.Equal<Formula>([new FormulaText("2"), Variable("a")], Assert.IsType<FormulaRow>(fraction.Denominator).Parts);
    }

    [Theory]
    [InlineData("(a + b)", "(", ")")]
    [InlineData("[a + b]", "[", "]")]
    [InlineData(@"\left( a + b \right)", "(", ")")]
    [InlineData(@"\left [a + b\right ]", "[", "]")]
    public void DelimitersStayTogetherForLayout(string source, string open, string close)
    {
        var row = Row(source);
        Assert.Equal(3, row.Count);
        Assert.Equal(new FormulaText(open), row[0]);
        Assert.Equal<Formula>([Variable("a"), new FormulaText("+"), Variable("b")], Assert.IsType<FormulaRow>(row[1]).Parts);
        Assert.Equal(new FormulaText(close), row[2]);
    }

    [Theory]
    [InlineData("x_i^2")]
    [InlineData("x^{2}_{i}")]
    [InlineData(" x _ i ^ 2 ")]
    public void EitherScriptOrderUsesOneBase(string source)
    {
        Assert.Equal(new FormulaScripts(Variable("x"), Variable("i"), new FormulaText("2")), FormulaSyntax.Parse(source));
    }

    [Fact]
    public void UnbracedScriptConsumesOnlyTheNextAtom()
    {
        Assert.Equal<Formula>([
            new FormulaScripts(Variable("x"), null, new FormulaText("1")), new FormulaText("23")
        ], Row("x^123"));
        Assert.Equal<Formula>([
            new FormulaScripts(Variable("x"), Variable("i"), null), Variable("j")
        ], Row("x_ij"));
        Assert.Equal(new FormulaScripts(Variable("x"), Variable("α"), new FormulaText("123")),
            FormulaSyntax.Parse(@"x_\alpha^{123}"));
        Assert.Equal(new FormulaScripts(Variable("x"), null, new FormulaRoot(Variable("y"))),
            FormulaSyntax.Parse(@"x^\sqrt{y}"));
        var scripts = Assert.IsType<FormulaScripts>(FormulaSyntax.Parse("{xy}^{-2}"));
        Assert.Equal<Formula>([Variable("x"), Variable("y")], Assert.IsType<FormulaRow>(scripts.Base).Parts);
        Assert.Equal<Formula>([new FormulaText("−"), new FormulaText("2")], Assert.IsType<FormulaRow>(scripts.Superscript).Parts);
    }

    [Fact]
    public void GreekLettersNumbersAndNamedFunctionsRetainTheirPresentation()
    {
        Assert.Equal<Formula>([
            new FormulaText("sin"), Variable("α"), new FormulaText("·"), Variable("π"),
            new FormulaText("≤"), new FormulaText("12.50"), new FormulaText("+"), new FormulaText("Ω")
        ], Row(@"\sin \alpha \cdot \pi \leq 12.50 + \Omega"));
        var sum = Assert.IsType<FormulaScripts>(FormulaSyntax.Parse(@"\sum_{i=1}^{\infty}"));
        Assert.Equal(new FormulaText("∑"), sum.Base);
        Assert.Equal(new FormulaText("∞"), sum.Superscript);
        Assert.Equal<Formula>([Variable("i"), new FormulaText("="), new FormulaText("1")],
            Assert.IsType<FormulaRow>(sum.Subscript).Parts);
    }

    [Fact]
    public void BracedTextPreservesSpacesAndUnicodeWithoutMathInterpretation()
    {
        Assert.Equal<Formula>([new FormulaText("  面積  A = "), Variable("π"),
            new FormulaScripts(Variable("r"), null, new FormulaText("2"))], Row(@"\text{  面積  A = }\pi r^2"));
    }

    [Theory]
    [InlineData(@"E=mc^2")]
    [InlineData(@"x = \frac{1}{1+\frac{1}{y}}")]
    [InlineData(@"\int_0^1 x^2 dx = \frac{1}{3}")]
    [InlineData(@"\lim_{x \to 0}\frac{\sin x}{x}=1")]
    [InlineData(@"\prod_{i=1}^n(a_i+b_i)")]
    [InlineData(@"0<x<1")]
    [InlineData(@"\cos^2(\theta) + \sin^2(\theta) = 1")]
    [InlineData(@"\left[\frac{\sqrt{x}}{2}\right]^3")]
    [InlineData(@"(\alpha,\beta)\in S")]
    [InlineData(@"x_{2,3}")]
    [InlineData(@"\Delta t \approx -3.2 \times 10^{-3}")]
    public void AcceptsCompleteSupportedExpressions(string source) => Assert.NotNull(FormulaSyntax.Parse(source));

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("()")]
    [InlineData("{}")]
    [InlineData("[ ]")]
    [InlineData("(x")]
    [InlineData("x)")]
    [InlineData("x + [a)")]
    [InlineData("x + (a]b")]
    [InlineData("{x}}")]
    [InlineData("x] + 1")]
    [InlineData(@"\left(x)")]
    [InlineData(@"(x\right)")]
    [InlineData(@"\left(x\right]")]
    [InlineData(@"\left. x\right)")]
    [InlineData(@"\frac12")]
    [InlineData(@"\frac{1}2")]
    [InlineData(@"\frac{}{x}")]
    [InlineData(@"\frac{x}{}")]
    [InlineData(@"\frac{1}{2")]
    [InlineData(@"\frac{{1}}")]
    [InlineData(@"\frac{1}{x+}")]
    [InlineData(@"\frac{1}{x}\")]
    [InlineData(@"\sqrt x")]
    [InlineData(@"\sqrt{}")]
    [InlineData(@"\sqrt[3]{x}")]
    [InlineData(@"\sqrt{x}#")]
    [InlineData("^2")]
    [InlineData("_i")]
    [InlineData("x^")]
    [InlineData("x^{}")]
    [InlineData("x^^2")]
    [InlineData("x_i_j")]
    [InlineData("x^2_i^3")]
    [InlineData("x^(2)")]
    [InlineData("x^-2")]
    [InlineData("x^_2")]
    [InlineData("x +")]
    [InlineData("x==2")]
    [InlineData("a++-b")]
    [InlineData("1.2.3")]
    [InlineData(@"a + \unknown{b}")]
    [InlineData(@"\sinus x")]
    [InlineData(@"\alphaBeta")]
    [InlineData(@"x = \sqrt{2}\undefined")]
    [InlineData(@"x = 2; y = 3")]
    [InlineData(@"x = 2, y = 3")]
    public void InvalidOrIncompleteExpressionsRejectTheEntireSource(string source) =>
        Assert.Null(FormulaSyntax.Parse(source));

    [Theory]
    [InlineData(@"$x$")]
    [InlineData(@"\[x\]")]
    [InlineData(@"x\\y")]
    [InlineData(@"\begin{matrix} x & y \end{matrix}")]
    [InlineData(@"\newcommand{\x}{7}\x")]
    [InlineData(@"\def\x{7}\x")]
    [InlineData(@"\input{file}")]
    [InlineData(@"\href{https://example.invalid}{x}")]
    [InlineData(@"\url{file:///tmp}")]
    [InlineData(@"\includegraphics{image}")]
    [InlineData(@"\htmlId{title}{x}")]
    [InlineData(@"\text{a \alpha}")]
    [InlineData(@"\text{{nested}}")]
    [InlineData(@"\text{unfinished")]
    [InlineData(@"\text{}")]
    [InlineData(@"\text{ }")]
    [InlineData(@"\text{www.example.invalid}")]
    [InlineData(@"\text{https://example.invalid}")]
    [InlineData(@"\text{javascript:example}")]
    [InlineData(@"\text{file:notes}")]
    [InlineData(@"\text{data:example}")]
    [InlineData(@"\text{<span>}")]
    [InlineData("x<em>y")]
    [InlineData("x [label](target)")]
    [InlineData("x % comment")]
    [InlineData("x\ty")]
    [InlineData("\\text{a\tb}")]
    [InlineData("x\ny")]
    [InlineData("x\r\n")]
    [InlineData("x\0")]
    [InlineData("x\u202e")]
    [InlineData("\\text{a\u200db}")]
    public void RejectsActiveSyntaxMarkupAndControlCharacters(string source) =>
        Assert.Null(FormulaSyntax.Parse(source));

    [Fact]
    public void SourceLimitIncludesSpacesAndBraces()
    {
        string source = @"\text{" + new string('a', 505) + "}";
        Assert.Equal(512, source.Length);
        Assert.NotNull(FormulaSyntax.Parse(source));
        Assert.Null(FormulaSyntax.Parse(" " + source));
        Assert.Null(FormulaSyntax.Parse(new string(' ', 513) + "x"));
    }

    [Fact]
    public void NodeLimitIncludesRowsDelimitersAndScripts()
    {
        string atoms = new('x', 127);
        Assert.Equal(127, Row(atoms).Count);
        Assert.Null(FormulaSyntax.Parse(atoms + "x"));
        Assert.NotNull(FormulaSyntax.Parse("(" + new string('a', 124) + ")"));
        Assert.Null(FormulaSyntax.Parse("(" + new string('a', 125) + ")"));
        string scripts = string.Concat(Enumerable.Repeat("x^2", 42));
        Assert.NotNull(FormulaSyntax.Parse(scripts + "a"));
        Assert.Null(FormulaSyntax.Parse(scripts + "ab"));
    }

    [Theory]
    [InlineData("{", "}")]
    [InlineData("(", ")")]
    [InlineData(@"\left[", @"\right]")]
    [InlineData(@"\sqrt{", "}")]
    [InlineData(@"\frac{1}{", "}")]
    [InlineData("x^{", "}")]
    [InlineData("x_{", "}")]
    public void AtMostEightNestedLevels(string start, string end)
    {
        string nested = "x";
        for (int i = 0; i < 8; i++) nested = start + nested + end;
        Assert.NotNull(FormulaSyntax.Parse(nested));
        Assert.Null(FormulaSyntax.Parse(start + nested + end));
    }

    [Fact]
    public void ScriptsCountNestingInBothTheirBaseAndTheirArguments()
    {
        string eight = string.Concat(Enumerable.Repeat(@"\sqrt{", 8)) + "x" + new string('}', 8);
        Assert.NotNull(FormulaSyntax.Parse(eight));
        Assert.Null(FormulaSyntax.Parse(eight + "^2"));
        Assert.Null(FormulaSyntax.Parse("x^" + eight));
        Assert.Null(FormulaSyntax.Parse("x_{i}^{" + eight + "}"));
    }
}
