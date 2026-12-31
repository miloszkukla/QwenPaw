using System.Text.Json;

namespace QwenPaw.OpenUI.Tests;

public class TableAndChartTests
{
    [Theory]
    [InlineData("""Table(["Name","Count"], [["Ada", 10],["Max", 5]])""")]
    [InlineData("""Table([Col("Name",["Ada","Max"]), Col("Count",[10,5])])""")]
    [InlineData("""Table("Example", [{key:"n",header:"Name"},{key:"c",header:"Count"}], [{n:"Ada",c:10},{n:"Max",c:5}])""")]
    [InlineData("""Table(["Name","Count"], [TableRow([Badge("Ada"), 10]),TableRow([TextContent("Max"),5])])""")]
    public void ReadOnlyColumnsAndRowsAgree(string table)
    {
        var document = OpenUiParser.Parse("root = " + table);
        var node = document.Root;
        Assert.False(node.Editable);
        Assert.Equal(OpenUiKind.Table, node.Kind);
        Assert.Equal(["Name", "Count"], node.Columns);
        Assert.Equal(["Ada", "10"], node.Rows[0]);
        Assert.Equal(["Max", "5"], node.Rows[1]);
        Assert.Throws<OpenUiException>(() => document.SetCell(node.Id, 0, 0, "edit"));
    }

    [Fact]
    public void BoundRowsAreCopiedAndTypedInExplicitDraftContext()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([table, Button("Review", @ToAssistant("Inspect", {items: $items})), Button("Reset", @Reset($items))])
            $items = [{id:"id1", values:["One",1,false,"2026-05-01","B","https://example.test/"]}]
            table = EditableTable("table", [
              {key:"name", type:"string"},
              {key:"qty", type:"number", header:"Qty"},
              {key:"ok", type:"checkbox"},
              {key:"date", type:"date"},
              {key:"choice", type:"select", options:["A",{value:"B",label:"Blue"}]},
              {key:"link", type:"url"}
            ], $items)
            """);
        var before = document.Root.Children[0];
        Assert.True(before.Editable);
        Assert.Equal(["text", "number", "boolean", "date", "select", "url"], before.ColumnTypes);
        Assert.Equal("Qty", before.Columns[1]);
        var updates = new[] { "Two", "2.5", "true", "2024-02-29", "A", "javascript:void(0)" };
        for (var i = 0; i < updates.Length; i++)
            document.SetCell(before.Id, 0, i, updates[i]);
        var result = document.Root.Children[0];
        Assert.Equal(updates, result.Rows[0]);
        Assert.Equal("One", before.Rows[0][0]);
        var draft = document.Activate("root/1")!;
        using var payload = JsonDocument.Parse(draft["Inspect\n\n".Length..]);
        var item = payload.RootElement.GetProperty("context").GetProperty("items")[0];
        Assert.Equal("id1", item.GetProperty("id").GetString());
        var values = item.GetProperty("values");
        Assert.Equal("Two", values[0].GetString());
        Assert.Equal(2.5, values[1].GetDouble());
        Assert.True(values[2].GetBoolean());
        Assert.Equal("javascript:void(0)", values[5].GetString());
        Assert.Null(document.Activate("root/2"));
        Assert.Equal(before.Rows[0], document.Root.Children[0].Rows[0]);
    }

    [Fact]
    public void LocalUnboundCellIsScopedToItsTableAndForm()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([form, table, Button("Outside", @ToAssistant("Outside"))])
            form = Form("edit", Button("Submit", @ToAssistant("Submit")), [table])
            table = EditableTable("items", [{key:"item"}], [["Original"]])
            """);
        var table = document.Root.Children[0].Children[0];
        document.SetCell(table.Id, 0, 0, "Updated");
        Assert.Equal("Original", document.Root.Children[1].Rows[0][0]);
        Assert.Equal("Updated", document.Root.Children[0].Children[0].Rows[0][0]);
        Assert.Equal("Outside", document.Activate("root/2"));
        var draft = document.Activate(document.Root.Children[0].Children[1].Id)!;
        Assert.Contains("Updated", draft, StringComparison.Ordinal);
        Assert.DoesNotContain("Original", draft, StringComparison.Ordinal);
        document.Reset();
        Assert.Equal("Original", document.Root.Children[0].Children[0].Rows[0][0]);
    }

    [Fact]
    public void BadCellEditsAreRejectedAtomically()
    {
        var document = OpenUiParser.Parse("""
            root = EditableTable("data", [
                {key:"num",type:"number"}, {key:"day",type:"date"},
                {key:"ok",type:"boolean"}, {key:"value",type:"select",options:["a","b"]}
            ], [[10, "2024-01-01", false, "a"]])
            """);
        document.SetCell("root", 0, 0, "11");
        var snapshot = document.Root;
        Assert.Throws<OpenUiException>(() => document.SetValue("root", "wrong API"));
        Assert.Throws<OpenUiException>(() => document.SetCell("root", -1, 0, "0"));
        Assert.Throws<OpenUiException>(() => document.SetCell("root", 0, 4, "0"));
        Assert.Throws<OpenUiException>(() => document.SetCell("root", 0, 0, "NaN"));
        Assert.Throws<OpenUiException>(() => document.SetCell("root", 0, 1, "2024-02-30"));
        Assert.Throws<OpenUiException>(() => document.SetCell("root", 0, 2, "yes"));
        Assert.Throws<OpenUiException>(() => document.SetCell("root", 0, 3, "c"));
        Assert.Same(snapshot, document.Root);
        Assert.Equal("11", snapshot.Rows[0][0]);
    }

    [Fact]
    public void DisabledTablesRemainReadOnly()
    {
        var document = OpenUiParser.Parse("""
            root = EditableTable("data", [{key:"name"}], [["A"]], {readOnly: true})
            """);
        Assert.False(document.Root.Editable);
        Assert.Throws<OpenUiException>(() => document.SetCell("root", 0, 0, "B"));
    }

    [Theory]
    [InlineData("BarChart", "bar")]
    [InlineData("LineChart", "line")]
    [InlineData("AreaChart", "area")]
    [InlineData("RadarChart", "radar")]
    [InlineData("ScatterChart", "scatter")]
    [InlineData("HorizontalBarChart", "bar")]
    public void NamedSeriesHaveLiveNumericValues(string component, string expected)
    {
        var document = OpenUiParser.Parse($$"""
            root = Stack([NumberInput("x", $x), chart])
            $x = 5
            chart = {{component}}("Title", ["Jan", "Feb"], [Series("Sales", [$x, $x * 2]), {name:"Target", data:[4,8]}])
            """);
        document.SetNumber("root/0", 8);
        var node = document.Root.Children[1];
        Assert.Equal(OpenUiKind.Chart, node.Kind);
        Assert.Equal(expected, node.ChartType);
        Assert.Equal("Title", node.Label);
        Assert.Equal(["Jan", "Feb"], node.Categories);
        Assert.Equal("Sales", node.Series[0].Name);
        Assert.Equal([8d, 16d], node.Series[0].Values);
        Assert.Equal([4d, 8d], node.Series[1].Values);
    }

    [Theory]
    [InlineData("""PieChart([PieSlice("Green", 4), PieSlice("Red", 6)])""")]
    [InlineData("""DonutChart([{label:"Green",value:4},{label:"Red",value:6}])""")]
    [InlineData("""BarChart(["Green","Red"], [4,6])""")]
    [InlineData("""LineChart([LineSeries("Hits", [4,6])], ["Green","Red"])""")]
    public void ChartShorthandPreservesCategories(string chart)
    {
        var node = OpenUiParser.Parse("root = " + chart).Root;
        Assert.Equal(["Green", "Red"], node.Categories);
        Assert.Equal([4d, 6d], Assert.Single(node.Series).Values);
    }

    [Fact]
    public void EditsRefreshReadOnlyTableAndChartThroughOneBinding()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([editor, summary, chart])
            $categories = ["One","Two"]
            $rows = [["One",3], ["Two",5]]
            editor = EditableTable("editable", [{key:"name"},{key:"count",type:"number"}], $rows)
            summary = Table(["Name","Count"], $rows)
            chart = LineChart($categories, [Series("Items", [$rows[0][1],$rows[1][1]])])
            """);
        var editor = document.Root.Children[0];
        document.SetCell(editor.Id, 0, 1, "7");
        Assert.Equal("7", document.Root.Children[1].Rows[0][1]);
        Assert.Equal([7d, 5d], Assert.Single(document.Root.Children[2].Series).Values);
        Assert.Equal("3", editor.Rows[0][1]);
        document.Reset();
        Assert.Equal([3d, 5d], Assert.Single(document.Root.Children[2].Series).Values);
    }

    [Fact]
    public void ArrayBindingsCanProvideSingleSeriesOrChoiceOptions()
    {
        var document = OpenUiParser.Parse("""
            root = Stack([BarChart($labels, $values), Select("color", $labels, $selected), current, change])
            $labels = ["Red", "Blue"]
            $values = [2, 4]
            $selected = "Red"
            current = TextContent($selected)
            change = Button("Update", @Set($values, [3, 5]))
            """);
        document.SetValue("root/1", "Blue");
        Assert.Equal("Blue", document.Root.Children[2].Text);
        Assert.Null(document.Activate("root/3"));
        Assert.Equal([3d, 5d], Assert.Single(document.Root.Children[0].Series).Values);
    }
}
