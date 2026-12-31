namespace QwenPaw.OpenUI.Tests;

public class RejectionTests
{
    [Theory]
    [InlineData("""TextContent(@Function("window.__openuiExecuted = true")())""")]
    [InlineData("""TextContent(@eval("window.__openuiExecuted = true"))""")]
    [InlineData("""TextContent(data.constructor.constructor("return window")()); data = {}""")]
    [InlineData("""Html("<img src=x onerror=alert(1)>")""")]
    [InlineData("""Button("Run", @Eval("alert(1)"))""")]
    [InlineData("""TextContent(result); result = Query("fetch", {url: "https://example.com/"})""")]
    [InlineData("""TextContent(result); result = Mutation("fetch", {url: "https://example.com/"})""")]
    [InlineData("""TextContent("Safe"); unused = @Run("do something")""")]
    [InlineData("""TextContent(window.location.href)""")]
    [InlineData("""TextContent(@Set($foo, 4)); $foo=0""")]
    [InlineData("""Button("Visit", @OpenUrl("https://example.test/"))""")]
    [InlineData("""Button("Visit", Action([@ToAssistant("Safe"), @OpenUrl("javascript:alert(1)")]))""")]
    [InlineData("""Image("https://example.test/")""")]
    [InlineData("""Input("credential", "Your password", "password")""")]
    [InlineData("""Input("secret", "Secret", {type:"hidden"})""")]
    [InlineData("""Button("Draft", @ToAssistant("Message", {__proto__: "value"}))""")]
    [InlineData("""TextContent("ok"); $foo = {constructor: null}""")]
    public void NoExecutableContentOrHostActionsAreAccepted(string expression) => Reject("root = " + expression);

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("only = TextContent(1)")]
    [InlineData("root = missing")]
    [InlineData("root = root")]
    [InlineData("root = a; a=b; b=c; c=a")]
    [InlineData("root = Stack([undefined])")]
    [InlineData("root = TextContent(3); root = TextContent(4)")]
    [InlineData("root = TextContent(0); unused = unused")]
    [InlineData("root = TextContent(1) extra=2")]
    [InlineData("root = TextContent(1e100)")]
    [InlineData("root = TextContent(1e+)")]
    [InlineData("root = TextContent(1 / 0)")]
    [InlineData("root = TextContent(0 % 0)")]
    [InlineData("root = TextContent([1][3])")]
    [InlineData("root = TextContent([1,2][0.5])")]
    [InlineData("root = TextContent(@Min([]))")]
    [InlineData("root = TextContent(@Round(1, 200))")]
    [InlineData("root = TextContent(@Average([true]))")]
    [InlineData("root = TextContent(\"bad\\uD800\")")]
    [InlineData("root = TextContent(\"bad\\u0000\")")]
    [InlineData("root = TextContent(\"bad\\u202e\")")]
    [InlineData("root = TextContent(\"bad\\q\")")]
    [InlineData("root = TextContent(\"unclosed")]
    [InlineData("root = TextContent(\"a\")\0")]
    [InlineData("root = TextContent({a:1, \"a\":2})")]
    [InlineData("root = TextContent($a); $a=$b; $b=1")]
    [InlineData("root = Card(\"No children\")")]
    [InlineData("root = Tabs([])")]
    [InlineData("root = Tabs([TextContent(1)])")]
    [InlineData("root = Form(\"f\", [], Buttons([]))")]
    [InlineData("root = Form(\"f\", buttons, [field,field]); buttons=Buttons([]); field=Input(\"name\")")]
    [InlineData("root = Form(\"f\", Buttons([]), [Form(\"g\", Buttons([]), [])])")]
    [InlineData("root = FormControl(\"name\", TextContent(\"not a field\"))")]
    [InlineData("root = Button(\"x\", Action([]))")]
    [InlineData("root = Button(\"x\", @Set(name, 2)); name=1")]
    [InlineData("root = Checkbox(\"a\", 2)")]
    [InlineData("root = Slider(\"x\", 0, 0)")]
    [InlineData("root = Slider(\"x\", 0, 1, 0)")]
    [InlineData("root = Slider(\"x\", 0, 2, 1, [1,2])")]
    [InlineData("root = Select(\"x\", [\"a\", \"a\"])")]
    [InlineData("root = Select(\"x\", [], \"unknown\")")]
    [InlineData("root = Table([], [])")]
    [InlineData("root = Table([\"A\"], [[1,2]])")]
    [InlineData("root = Table([Col(\"A\",[1]), Col(\"B\",[])])")]
    [InlineData("root = EditableTable(\"x\", [{key:\"a\",type:\"script\"}], [[1]])")]
    [InlineData("root = EditableTable(\"x\", [{key:\"a\"}], [{id:1,values:[1]},{id:1,values:[2]}])")]
    [InlineData("root = PieChart([\"A\"], [-1])")]
    [InlineData("root = BarChart([\"A\"], [Series(\"N\", [1,2])])")]
    [InlineData("root = LineChart([\"A\"], [{name:\"N\",data:[\"not a number\"]}])")]
    public void InvalidProgramsFailWithAControlledError(string source) => Reject(source);

    [Fact]
    public void ExpansionDepthWorkAndSourceLimitsAreIndependent()
    {
        Reject("root = TextContent(1)" + new string(' ', OpenUiParser.MaximumSourceLength));
        Reject("root = TextContent(\"" + new string('x', 8193) + "\")");
        Reject("root = TextContent(" + new string('(', 1000) + "0" + new string(')', 1000) + ")");
        Reject("root = TextContent(" + string.Join('+', Enumerable.Repeat("1", 1500)) + ")");
        Reject("root = TextContent(" + new string('-', 2000) + "1)");
        Reject("root = TextContent(@Count([" + string.Join(',', Enumerable.Repeat("0", 257)) + "]))");
        Reject("root = TextContent(1)\n" + string.Join('\n', Enumerable.Range(0, 256).Select(i => $"x{i}=0")));
        Reject("root = n0\n" + string.Join('\n', Enumerable.Range(0, 80).Select(i => $"n{i}=n{i + 1}")) +
            "\nn80=TextContent(1)");
        Reject("root = n0\n" + string.Join('\n', Enumerable.Range(0, 12).Select(i =>
            $"n{i}=Stack([n{i + 1},n{i + 1}])")) + "\nn12=Input(\"x\")");
        Reject("root = TextContent(@Count(n0))\n" + string.Join('\n', Enumerable.Range(0, 16).Select(i =>
            $"n{i}=[n{i + 1},n{i + 1}]")) + "\nn16=0");
        Reject("root = Stack([" + string.Join(',', Enumerable.Repeat("a", 50)) + "])\na=TextContent(\"" +
            new string('x', 8192) + "\")");
    }

    [Fact]
    public void ErrorsNeverEchoPrivateFieldTextOrSourceLines()
    {
        Assert.False(OpenUiParser.TryParse("""root = TextContent("private draft" + missing)""",
            out var result, out var error));
        Assert.Null(result);
        Assert.NotNull(error);
        Assert.DoesNotContain("private draft", error, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidUtf16IsNotReplacedOrAllowedThrough()
    {
        Reject("root = TextContent(\"" + new string('\ud800', 1) + "\")");
        var doc = OpenUiParser.Parse("""root = Input("name")""");
        Assert.Throws<OpenUiException>(() => doc.SetValue("root", new string('\udc00', 1)));
    }

    [Fact]
    public void AllTruncatedPrefixesAndSingleCharacterMutationsHaveTypedOutcomes()
    {
        const string example = """
            root = Stack([field, submit, Table(["Name"], [[1]])])
            field = FormControl("Value", NumberInput("count", $value))
            submit = Button("Submit", @ToAssistant("Go", {value: $value}))
            $value = 1
            """;
        for (var i = 0; i < example.Length; i++)
        {
            Check(example[..i]);
            foreach (var token in "\"{}[]()@$.,+/\\\0")
                Check(example[..i] + token + example[(i + 1)..]);
        }

        static void Check(string source)
        {
            var accepted = OpenUiParser.TryParse(source, out var document, out var error);
            Assert.Equal(accepted, document is not null);
            Assert.Equal(accepted, error is null);
        }
    }

    private static void Reject(string source)
    {
        Assert.False(OpenUiParser.TryParse(source, out var document, out var error));
        Assert.Null(document);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.InRange(error.Length, 1, 256);
    }
}
