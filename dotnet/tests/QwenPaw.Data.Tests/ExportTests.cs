using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;

namespace QwenPaw.Data.Tests;

public sealed class ExportTests : DataFixture
{
    private static readonly XNamespace Svg = "http://www.w3.org/2000/svg";

    [Fact]
    public async Task ChartProjectionKeepsTheZeroLineAndSignedValuesInsideTheExportedRange()
    {
        await File.WriteAllTextAsync(Source, "label,amount\nA,-9\nB,0\nC,17\n");
        await Workspace.ImportCsvAsync("costs", Source);
        var result = await Workspace.QueryAsync("costs", "SELECT label, amount FROM records ORDER BY amount");
        var plot = Chart.Project(result, "label", "amount");
        Assert.Equal(["A", "B", "C"], plot.Labels);
        Assert.Equal([-9d, 0, 17], plot.Values);
        Assert.All(plot.Values, v => Assert.InRange(plot.Position(v), 0, 1));
        Assert.True(plot.Position(-9) < plot.Position(0));
        Assert.True(plot.Position(0) < plot.Position(17));
        var zero = await Workspace.QueryAsync("costs", "SELECT label, 0 AS amount FROM records");
        Assert.Equal(0, Chart.Project(zero, "label", "amount").Position(0));
        Assert.Throws<DataAnalysisException>(() => Chart.Project(result, "label", "label"));
        Assert.Throws<DataAnalysisException>(() => Chart.Project(result, "amount", "label"));
    }

    [Fact]
    public async Task CsvGuardsFormulaLikeTextAndPreservesOrdinaryNegativeNumbers()
    {
        await File.WriteAllTextAsync(Source, "label,amount\n\"  =1+1\",-5\n+input,3\n@x,4\n\"-x\",5\n＝bad,0\n\"a,b\"\"c\",6\n\"a\nb\",7\n");
        var info = await Workspace.ImportCsvAsync("costs", Source);
        var result = await Workspace.QueryAsync(info.Id, "SELECT label AS [=name], amount FROM records ORDER BY amount");
        var csv = await Workspace.ExportAsync(info.Id, result.Id, DataFormat.Csv);
        Assert.Equal("text/csv", csv.MediaType);
        Assert.EndsWith(".csv", csv.FileName);
        var text = Encoding.UTF8.GetString(csv.Content);
        Assert.StartsWith("\"'=name\",\"amount\"\r\n", text);
        Assert.Contains("\"'  =1+1\",-5", text);
        Assert.Contains("\"'+input\",3", text);
        Assert.Contains("\"'@x\",4", text);
        Assert.Contains("\"'-x\",5", text);
        Assert.Contains("\"'＝bad\",0", text);
        Assert.Contains("\"a,b\"\"c\",6", text);
        Assert.Contains("\"a\nb\",7", text);
        var json = await Workspace.ExportAsync(info.Id, result.Id, DataFormat.Json);
        Assert.Equal("application/json", json.MediaType);
        var document = JsonElement.Parse(json.Content);
        Assert.Equal("  =1+1", document.GetProperty("rows")[0][0].GetString());
        Assert.Equal(info.SourceSha256, document.GetProperty("trace").GetProperty("sourceSha256").GetString());
        Assert.Equal("=name", document.GetProperty("columns")[0].GetString());
    }

    [Fact]
    public async Task MarkdownListsSourceQueryAndLimitsWhileEscapingTableContent()
    {
        await File.WriteAllTextAsync(Source, "text\n<script>run()</script>|[]\nmore\n");
        await Workspace.ImportCsvAsync("messages", Source);
        const string sql = "SELECT text FROM records";
        var result = await Workspace.QueryAsync("messages", sql, 1);
        var report = await Workspace.ExportAsync("messages", result.Id, DataFormat.Markdown);
        Assert.EndsWith(".md", report.FileName);
        Assert.Equal("text/markdown", report.MediaType);
        var text = Encoding.UTF8.GetString(report.Content);
        Assert.Contains(result.Trace.SourceSha256, text);
        Assert.Contains(result.Trace.Id, text);
        Assert.Contains(result.Trace.Revision, text);
        Assert.Contains("Partial result", text);
        Assert.Contains("    " + sql, text);
        Assert.DoesNotContain("<script>", text);
        Assert.Contains("\\|\\[\\]", text);
        Assert.DoesNotContain(Home, text);
    }

    [Theory]
    [InlineData(DataFormat.Bar)]
    [InlineData(DataFormat.Line)]
    public async Task SvgUsesInvariantNumbersEscapedTextAndOnlyStaticMarkup(DataFormat format)
    {
        await File.WriteAllTextAsync(Source, "label,amount\n\"<script>alert('x')</script>\",5.5\nA&B,-3.1\nC,0\n");
        await Workspace.ImportCsvAsync("labels", Source);
        var result = await Workspace.QueryAsync("labels", "SELECT label, amount FROM records ORDER BY amount");
        var old = CultureInfo.CurrentCulture;
        DataArtifact artifact;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            artifact = await Workspace.ExportAsync("labels", result.Id, format, "label", "amount");
        }
        finally { CultureInfo.CurrentCulture = old; }
        Assert.Equal("image/svg+xml", artifact.MediaType);
        Assert.EndsWith(".svg", artifact.FileName);
        var xml = Encoding.UTF8.GetString(artifact.Content);
        var root = XElement.Parse(xml);
        Assert.Equal(Svg + "svg", root.Name);
        Assert.Equal("img", (string?)root.Attribute("role"));
        Assert.Contains("5.5", root.Element(Svg + "desc")!.Value);
        Assert.Contains("-3.1", root.Element(Svg + "desc")!.Value);
        Assert.Contains("A&B", root.Element(Svg + "desc")!.Value);
        Assert.Contains("&lt;script&gt;", xml);
        Assert.DoesNotContain("<script>", xml);
        Assert.DoesNotContain(root.DescendantsAndSelf().Attributes(), a => a.Name.LocalName is "href" or "onload" or "onclick");
        Assert.All(root.Descendants(), e => Assert.Contains(e.Name.LocalName,
            new[] { "title", "desc", "rect", "g", "polygon", "text", "circle" }));
        Assert.Equal(3, root.Elements(Svg + "g").Count());
        if (format == DataFormat.Line)
            Assert.Equal(3, root.Descendants(Svg + "circle").Count());
        else
            Assert.All(root.Elements(Svg + "g"), mark => Assert.NotNull(mark.Element(Svg + "rect")));
        var repeated = await Workspace.ExportAsync("labels", result.Id, format, "label", "amount");
        Assert.Equal(artifact.Content, repeated.Content);
    }

    [Theory]
    [InlineData("SELECT day, value FROM records WHERE value < 0", "day", "value")]
    [InlineData("SELECT day, value FROM records", "day", "missing")]
    [InlineData("SELECT day, value FROM records", "day", "day")]
    [InlineData("SELECT day, value FROM records", "value", "day")]
    [InlineData("SELECT NULL AS day, value FROM records", "day", "value")]
    [InlineData("SELECT day, NULL AS value FROM records", "day", "value")]
    public async Task InvalidChartRequestsDoNotInventValues(string sql, string x, string y)
    {
        await SalesAsync();
        var result = await Workspace.QueryAsync("sales", sql);
        var error = await Assert.ThrowsAsync<DataAnalysisException>(() =>
            Workspace.ExportAsync("sales", result.Id, DataFormat.Bar, x, y));
        Assert.Equal(DataFailure.Chart, error.Failure);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1e308")]
    [InlineData("5e-324")]
    [InlineData("-0.0001")]
    public async Task DegenerateAndExtremeScalesHaveFiniteCoordinates(string value)
    {
        await SalesAsync();
        var result = await Workspace.QueryAsync("sales", $"SELECT day, {value} AS y FROM records");
        var artifact = await Workspace.ExportAsync("sales", result.Id, DataFormat.Line, "day", "y");
        string xml = Encoding.UTF8.GetString(artifact.Content);
        Assert.DoesNotContain("NaN", xml);
        Assert.DoesNotContain("Infinity", xml);
        Assert.Equal(4, XElement.Parse(xml).Elements(Svg + "g").Count());
    }
}
