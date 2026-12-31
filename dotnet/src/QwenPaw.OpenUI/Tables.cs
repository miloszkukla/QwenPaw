namespace QwenPaw.OpenUI;

internal sealed partial class Frame
{
    private OpenUiNode Table(Term term, string id)
    {
        term.Arity(1, 3);
        var args = term.Args;
        var title = "";
        var columns = new List<string>();
        var rows = new List<IReadOnlyList<string>>();
        var keys = new List<string>();
        if (args.Length == 3)
            title = data.Text(args[0]);
        var index = args.Length == 3 ? 1 : 0;
        var headers = data.Items(args[index], 16).Select(data.Resolve).ToArray();
        if (headers.Length == 0)
            throw new OpenUiException("Expected 1 to 16 table columns.");
        if (args.Length == 1)
        {
            var values = new List<string[]>();
            foreach (var header in headers)
            {
                if (header.Kind is not ("Col" or "TableColumn"))
                    throw new OpenUiException("Expected Col(header, values) table columns.");
                header.Arity(2, 3);
                columns.Add(data.Text(header.Args[0]));
                var cells = data.Items(header.Args[1], 100).Select(Cell).ToArray();
                if (values.Count > 0 && values[0].Length != cells.Length)
                    throw new OpenUiException("Mismatched table column lengths.");
                values.Add(cells);
            }
            for (var i = 0; i < values[0].Length; i++)
                rows.Add(values.Select(column => column[i]).ToList().AsReadOnly());
        }
        else
        {
            foreach (var header in headers)
            {
                if (header.Kind is "Col" or "TableColumn")
                {
                    header.Arity(1, 2);
                    var key = data.Text(header.Args[0]);
                    keys.Add(key);
                    columns.Add(data.Text(header.At(1), key));
                }
                else if (data.Read(header) is Dictionary<string, object?> map)
                {
                    var key = Data.Format(map.GetValueOrDefault("key"));
                    var label = Data.Format(map.GetValueOrDefault("header") ?? map.GetValueOrDefault("label") ?? key);
                    columns.Add(label);
                    keys.Add(key.Length == 0 ? label : key);
                }
                else
                {
                    var key = data.Text(header);
                    keys.Add(key);
                    columns.Add(key);
                }
            }
            foreach (var item in data.Items(args[index + 1], 100).Select(data.Resolve))
            {
                List<string> cells;
                if (item.Kind == "object" && data.Read(item) is Dictionary<string, object?> map)
                {
                    if (map.GetValueOrDefault("values") is object?[] values)
                        cells = values.Select(Data.Format).ToList();
                    else
                        cells = keys.Select(key => Data.Format(map.GetValueOrDefault(key))).ToList();
                }
                else
                {
                    var row = item.Kind == "TableRow" && item.Args.Length == 1 ? item.Args[0] : item;
                    cells = data.Items(row, 16).Select(Cell).ToList();
                }
                if (cells.Count != columns.Count)
                    throw new OpenUiException("Mismatched table row length.");
                rows.Add(cells.AsReadOnly());
            }
        }
        if (columns.Any(string.IsNullOrWhiteSpace))
            throw new OpenUiException("A table header cannot be empty.");
        return new OpenUiNode
        {
            Id = id, Kind = OpenUiKind.Table, Label = title,
            Columns = columns.AsReadOnly(), Rows = rows.AsReadOnly()
        };
    }

    private string Cell(Term term)
    {
        var cell = data.Resolve(term);
        if (cell.Kind is "Badge" or "TextContent" or "Text")
        {
            cell.Arity(1, 3);
            return data.Text(cell.Args[0]);
        }
        return data.Text(cell);
    }

    private OpenUiNode Chart(Term term, string id)
    {
        term.Arity(1, 4);
        var args = term.Args.ToList();
        var title = "";
        if (args.Count > 1 && data.Resolve(args[^1]).Kind == "object")
            args.RemoveAt(args.Count - 1);
        if (args.Count > 1 && !data.IsList(args[0]))
        {
            title = data.Text(args[0]);
            args.RemoveAt(0);
        }
        var categories = new List<string>();
        var result = new List<OpenUiSeries>();
        if (args.Count == 1)
        {
            var values = new List<double>();
            foreach (var point in data.Items(args[0], 100).Select(data.Resolve))
            {
                if (point.Kind == "PieSlice")
                {
                    point.Arity(2, 3);
                    categories.Add(data.Text(point.Args[0]));
                    values.Add(data.Number(point.Args[1]));
                }
                else if (data.Read(point) is Dictionary<string, object?> map)
                {
                    categories.Add(Data.Format(map.GetValueOrDefault("label") ?? map.GetValueOrDefault("name")));
                    values.Add(Data.Number(map.GetValueOrDefault("value")));
                }
                else
                    throw new OpenUiException("Expected named chart data points.");
            }
            result.Add(new(title.Length == 0 ? "Value" : title, values.AsReadOnly()));
        }
        else if (args.Count == 2)
        {
            var categoriesArg = args[0];
            var seriesArg = args[1];
            var first = data.Items(categoriesArg, 100);
            if (first.Length > 0 && IsSeries(data.Resolve(first[0])))
                (categoriesArg, seriesArg) = (seriesArg, categoriesArg);
            categories.AddRange(data.Items(categoriesArg, 100).Select(data.Text));
            var series = data.Items(seriesArg, 100).Select(data.Resolve).ToArray();
            if (series.Length > 0 && !IsSeries(series[0]))
                result.Add(new("Value", series.Select(data.Number).ToList().AsReadOnly()));
            else
            {
                if (series.Length > 8)
                    throw new OpenUiException("Too many chart series.");
                foreach (var item in series)
                    result.Add(Series(item));
            }
        }
        else
            throw new OpenUiException("Invalid chart arguments.");

        if (categories.Count == 0 || result.Count == 0 || categories.Any(string.IsNullOrWhiteSpace)
            || result.Any(s => string.IsNullOrWhiteSpace(s.Name) || s.Values.Count != categories.Count))
            throw new OpenUiException("Each chart series needs one value per category.");
        if (term.Kind is "PieChart" or "DonutChart" && (result.Count != 1 ||
            result[0].Values.Any(x => x < 0) || result[0].Values.All(x => x == 0)))
            throw new OpenUiException("Expected one nonnegative series with a positive total.");
        return new OpenUiNode
        {
            Id = id, Kind = OpenUiKind.Chart, Label = title,
            ChartType = term.Kind == "HorizontalBarChart" ? "bar" : term.Kind[..^5].ToLowerInvariant(),
            Categories = categories.AsReadOnly(), Series = result.AsReadOnly()
        };
    }

    private static bool IsSeries(Term term) => term.Kind is "Series" or "ChartSeries" or "BarSeries"
        or "LineSeries" or "AreaSeries" or "object";

    private OpenUiSeries Series(Term item)
    {
        if (!IsSeries(item))
            throw new OpenUiException("Invalid chart series.");
        string name;
        object? values;
        if (item.Kind == "object" && data.Read(item) is Dictionary<string, object?> map)
        {
            name = Data.Format(map.GetValueOrDefault("name") ?? map.GetValueOrDefault("label"));
            values = map.GetValueOrDefault("values") ?? map.GetValueOrDefault("data");
        }
        else
        {
            item.Arity(2, 3);
            name = data.Text(item.Args[0]);
            values = data.Read(item.Args[1]);
        }
        if (values is not object?[] numbers || numbers.Length > 100)
            throw new OpenUiException("Expected a sequence of chart values.");
        return new OpenUiSeries(name, numbers.Select(Data.Number).ToList().AsReadOnly());
    }
}
