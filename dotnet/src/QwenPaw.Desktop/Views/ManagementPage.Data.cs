using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using QwenPaw.Data;
using QwenPaw.Scroll;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private string? _selectedData;
    private DataResult? _result;
    private string? _sql;
    private string _rowLimit = "100";
    private bool _showResult;

    private async Task AnalysisAsync()
    {
        var data = Host.Data(_agentId);
        Add(Pair(Text(Agent.Name + "’s datasets", "section"),
            Row(ActionButton("Import CSV", () => ImportDataAsync(data, false), "primary"),
                ActionButton("Import SQLite", () => ImportDataAsync(data, true)))),
            Text("Queries use a private, read-only snapshot. Each saved result records the query, columns and source version."));
        var items = await data.ListAsync(Token);
        if (_tab != "Data" || Token.IsCancellationRequested) return;
        if (items.Count == 0)
        {
            Add(Card(Text("Import a local file", "section"),
                Text("Choose a CSV with column headers or select tables from a SQLite database. The source stays unchanged.")));
            return;
        }
        var dataset = items.FirstOrDefault(d => d.Id == _selectedData) ?? items[0];
        if (_selectedData != dataset.Id || _result != null && _result.Trace.Revision != dataset.Revision)
        {
            _result = null;
            _sql = null;
        }
        _selectedData = dataset.Id;
        var choose = Select(items.Select(i => i.Id), dataset.Id);
        choose.SelectionChanged += async (_, _) =>
        {
            if (choose.SelectedItem is not string id || id == _selectedData) return;
            _selectedData = id;
            _result = null;
            _sql = null;
            await _shell.GuardAsync(LoadAsync);
        };
        var schema = Stack();
        foreach (var table in dataset.Tables)
        {
            schema.Children.Add(Text($"{table.Name} · {table.RowCount:N0} rows", "label"));
            schema.Children.Add(Selectable(string.Join("    ", table.Columns.Select(c => c.Name + " " + c.Type)), true));
        }
        var actions = Row(ActionButton("Remove snapshot", async () =>
        {
            if (!await _shell.Actions.ConfirmAsync("Remove this dataset?",
                $"Delete {dataset.Id}, its query history and saved results from this agent?", "Remove")) return;
            await data.RemoveAsync(dataset.Id, Token);
            _selectedData = null;
            _result = null;
            await LoadAsync();
        }, "danger"));
        var summary = Stack(Pair(Field("Dataset", choose), actions),
            Text($"{(dataset.Kind == DataKind.Csv ? "CSV" : "SQLite")} · " +
                $"{(dataset.Tables.Length == 1 ? "1 table" : dataset.Tables.Length + " tables")} · Imported {dataset.ImportedAt.LocalDateTime:g}"),
            new Expander { Header = "Table definitions", Content = schema });
        if (dataset.Description is { Length: > 0 } note) summary.Children.Add(Text(note));
        if (_shell.Chat is { Channel: "console", Archived: false } chat && chat.AgentId == _agentId)
        {
            var linked = Host.SelectedData(chat.Id);
            var active = linked.TryGetValue(dataset.Id, out var granted) && granted == dataset.Revision;
            var caption = active ? "Unlink" : "Link to chat";
            summary.Children.Add(Pair(Stack(Text(chat.Name, "label"),
                Text(active ? "Linked. Every model query needs approval." : "This snapshot is private to the data viewer.")),
                ActionButton(caption, async () =>
                {
                    if (!active && !await _shell.Actions.ConfirmAsync("Link dataset to chat?",
                        $"Allow {Agent.Name} to request data from {dataset.Id} in “{chat.Name}”? Approved results go to the model.", "Link")) return;
                    var retained = items.Where(i => linked.TryGetValue(i.Id, out var revision) && revision == i.Revision &&
                        i.Id != dataset.Id).Select(i => i.Id).ToList();
                    if (!active) retained.Add(dataset.Id);
                    var versions = items.Where(i => retained.Contains(i.Id)).ToDictionary(i => i.Id, i => i.Revision);
                    await Host.SelectDataAsync(chat.Id, retained, Token, versions);
                    await LoadAsync();
                })));
        }
        Add(new Border { Classes = { "card" }, Child = summary });

        var sql = Entry(_sql ?? $"SELECT * FROM \"{dataset.Tables[0].Name.Replace("\"", "\"\"")}\" LIMIT 25", lines: 3);
        sql.Classes.Add("code");
        var maxRows = Entry(_rowLimit);
        maxRows.Width = 80;
        Add(Card(Field("Read-only SQL", sql), Row(ActionButton("Run query", async () =>
        {
            _sql = Value(sql);
            _result = await data.QueryAsync(dataset.Id, _sql, int.Parse(Value(maxRows)), Token);
            _rowLimit = Value(maxRows);
            _showResult = true;
            await LoadAsync();
        }, "primary"), Text("Maximum rows"), maxRows)));
        if (_result is { } result)
        {
            var card = ResultCard(data, result);
            Add(card);
            if (_showResult) Dispatcher.UIThread.Post(() => card.BringIntoView(), DispatcherPriority.Loaded);
            _showResult = false;
        }
        var history = await data.HistoryAsync(dataset.Id, Token);
        if (_tab != "Data" || _selectedData != dataset.Id) return;
        Add(Text("Recent queries", "section"), ListItems(history, trace =>
            Card(Pair(Stack(Selectable(trace.Sql, true), Text($"{trace.CreatedAt.LocalDateTime:g} · {trace.RowCount} rows · {trace.DurationMilliseconds} ms")),
                ActionButton("Open result", async () =>
                {
                    _result = await data.GetResultAsync(dataset.Id, trace.Id, Token);
                    _sql = _result.Trace.Sql;
                    _showResult = true;
                    await LoadAsync();
                }))), "Run a query to save its result.", 8));
    }

    private async Task ImportDataAsync(DataWorkspace data, bool sqlite)
    {
        if (await PickPathAsync(sqlite ? "Choose a SQLite database" : "Choose a CSV file") is not { } path) return;
        var name = Entry(string.Concat(Path.GetFileNameWithoutExtension(path).Select(c => char.IsAsciiLetterOrDigit(c) ? c : '_')).Trim('_'));
        var description = Entry(lines: 2);
        var form = Stack(Text(Path.GetFileName(path), "section"), Field("Dataset ID", name),
            Text("Use letters, digits, hyphens or underscores."), Field("Description (optional)", description));
        var tables = new List<CheckBox>();
        if (sqlite)
        {
            var names = await data.ListTablesAsync(path, Token);
            form.Children.Add(Text("Choose tables to include", "label"));
            foreach (var table in names)
            {
                var check = Toggle(table, false);
                tables.Add(check);
                form.Children.Add(check);
            }
        }
        if (!await WindowActions.DialogAsync(Owner, "Import a private snapshot", form, "Import")) return;
        var imported = sqlite
            ? await data.ImportSqliteAsync(Value(name), path,
                tables.Where(t => t.IsChecked == true).Select(t => (string)t.Content!).ToArray(), Optional(description), Token)
            : await data.ImportCsvAsync(Value(name), path, Optional(description), Token);
        _selectedData = imported.Id;
        _result = null;
        _sql = null;
        await ReloadAsync("Imported " + imported.Id);
    }

    private Control ResultCard(DataWorkspace data, DataResult result)
    {
        var trace = result.Trace;
        var grid = new Grid { ColumnSpacing = 18, RowSpacing = 7 };
        foreach (var _ in result.Columns) grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        // Keep the visual tree bounded even for wide tables. Full values are in the export.
        void AddLine(int index, string[] values)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < values.Length; c++)
            {
                var value = values[c];
                var cell = Text(TextBounds.Clip(value, 200), index == 0 ? "label" : "body");
                cell.MaxWidth = 240;
                cell.HorizontalAlignment = HorizontalAlignment.Left;
                Grid.SetRow(cell, index);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        AddLine(0, result.Columns);
        int limit = Math.Min(result.Rows.Length, Math.Min(50, 600 / result.Columns.Length));
        for (int i = 0; i < limit; i++)
            AddLine(i + 1, result.Rows[i].Select(v => v.ValueKind == System.Text.Json.JsonValueKind.Null ? "NULL" : v.ToString()).ToArray());
        var preview = new ScrollViewer
        {
            MaxHeight = 340, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = grid
        };
        var views = Row();
        var details = Text($"Showing {limit:N0} of {trace.RowCount:N0} saved rows · " +
            $"{trace.DurationMilliseconds} ms" + (trace.Truncated ? " · Query truncated" : ""));
        var output = Stack(Pair(Text("Query result", "section"), views), details, preview);
        var x = Select(result.Columns, result.Columns[0]);
        var numeric = Enumerable.Range(1, result.Columns.Length - 1).LastOrDefault(i =>
            result.Rows.All(row => row[i].ValueKind == System.Text.Json.JsonValueKind.Number), result.Columns.Length - 1);
        var y = Select(result.Columns, result.Columns[numeric]);
        async Task ExportAsync(DataFormat format)
        {
            var artifact = await data.ExportAsync(trace.DatasetId, trace.Id, format,
                x.SelectedItem as string, y.SelectedItem as string, Token);
            if (await SavePathAsync("Save result", artifact.FileName) is not { } path) return;
            await File.WriteAllBytesAsync(path, artifact.Content, Token);
            _shell.Report("Saved " + Path.GetFileName(path), false);
        }
        var actions = Row(ActionButton("Save CSV", () => ExportAsync(DataFormat.Csv)),
            ActionButton("JSON", () => ExportAsync(DataFormat.Json)), ActionButton("Markdown", () => ExportAsync(DataFormat.Markdown)),
            ActionButton("Copy SQL", () => _shell.Actions.CopyAsync(trace.Sql)));
        output.Children.Add(actions);
        if (result.Columns.Length > 1 && trace.RowCount is > 0 and <= 100)
        {
            var type = Select(["Bar", "Line"], "Bar");
            var plot = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            var label = Text("");
            AutomationProperties.SetLiveSetting(label, AutomationLiveSetting.Polite);
            var caption = Text("", "label");
            DataFormat SelectedFormat() => type.SelectedItem is "Line" ? DataFormat.Line : DataFormat.Bar;
            var save = ActionButton("Save SVG", () => ExportAsync(SelectedFormat()), "primary");
            var fields = new Grid { ColumnDefinitions = new("*,*,*"), ColumnSpacing = 12 };
            foreach (var field in new[] { Field("Labels", x), Field("Values", y), Field("Chart type", type) })
            {
                Grid.SetColumn(field, fields.Children.Count);
                fields.Children.Add(field);
            }
            var chart = Stack(fields, Pair(caption, save), plot, label);
            chart.IsVisible = false;
            chart.AttachedToVisualTree += (_, _) => _scroll.SizeChanged += KeepChartVisible;
            chart.DetachedFromVisualTree += (_, _) => _scroll.SizeChanged -= KeepChartVisible;
            output.Children.Add(chart);
            var tableButton = new Button { Content = "Table" };
            var chartButton = new Button { Content = "Chart" };
            tableButton.Click += (_, _) => Show(false);
            chartButton.Click += (_, _) => Show(true);
            views.Children.Add(tableButton);
            views.Children.Add(chartButton);
            void KeepChartVisible(object? sender, SizeChangedEventArgs e)
            {
                if (!chart.IsVisible || e.NewSize.Height >= e.PreviousSize.Height ||
                    chart.TranslatePoint(default, _scroll) is not { Y: >= 0 } start || start.Y >= e.PreviousSize.Height)
                    return;
                Dispatcher.UIThread.Post(() => output.BringIntoView(), DispatcherPriority.Loaded);
            }
            void Show(bool draw)
            {
                tableButton.Classes.Set("active", !draw);
                chartButton.Classes.Set("active", draw);
                details.IsVisible = actions.IsVisible = preview.IsVisible = !draw;
                chart.IsVisible = draw;
                if (draw) Redraw();
                Dispatcher.UIThread.Post(() => output.BringIntoView(), DispatcherPriority.Loaded);
            }
            void Redraw()
            {
                if (!chart.IsVisible) return;
                var axis = x.SelectedItem as string;
                var value = y.SelectedItem as string;
                try
                {
                    var series = Chart.Project(result, axis, value);
                    caption.Text = $"{value} by {axis} · {series.Values.Length:N0} rows" +
                        (trace.Truncated ? " · Partial result" : "");
                    label.Text = "Point to a value or use the arrow keys.";
                    plot.Content = new DataChart(series, SelectedFormat(), caption.Text, text => label.Text = text);
                    save.IsEnabled = true;
                }
                catch (DataAnalysisException ex) when (ex.Failure == DataFailure.Chart)
                {
                    caption.Text = "Check your columns";
                    label.Text = ex.Message;
                    plot.Content = null;
                    save.IsEnabled = false;
                }
            }
            tableButton.Classes.Add("active");
            foreach (var choice in new[] { x, y, type }) choice.SelectionChanged += (_, _) => Redraw();
        }
        else if (trace.RowCount > 100)
            output.Children.Add(Text("Limit the result to 100 rows to preview a chart."));
        output.Children.Add(new Expander { Header = "Source and query details", Content = Selectable(
            new StringBuilder(trace.Sql).Append("\nSnapshot SHA-256   ").AppendLine(trace.SourceSha256)
                .AppendLine("Result   " + trace.Id).AppendJoin('\n', trace.Reads.Select(r => r.Table + " · " + string.Join(", ", r.Columns))).ToString(), true) });
        return new Border { Classes = { "card" }, Child = output };
    }
}
