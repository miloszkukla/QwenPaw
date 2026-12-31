using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using QwenPaw.OpenUI;

namespace QwenPaw.Desktop.Views;

public sealed partial class InteractiveAnswer
{
    private Control Table(OpenUiNode node)
    {
        var grid = new Grid { RowSpacing = 6, ColumnSpacing = 16, Margin = new Thickness(0, 3, 10, 10) };
        var cells = new List<Control>();
        int rows = -1;
        string[] columns = [];

        void Populate(OpenUiNode table)
        {
            if (table.Rows.Count != rows || !columns.SequenceEqual(table.Columns))
            {
                grid.Children.Clear();
                grid.ColumnDefinitions.Clear();
                grid.RowDefinitions.Clear();
                rows = table.Rows.Count;
                columns = table.Columns.ToArray();
                cells.Clear();
                grid.RowDefinitions.Add(new(GridLength.Auto));
                for (int i = 0; i < columns.Length; i++)
                {
                    grid.ColumnDefinitions.Add(new(GridLength.Auto));
                    var column = Text(columns[i], "label");
                    column.MaxWidth = 210;
                    grid.Children.Add(column);
                    Grid.SetColumn(column, i);
                }
                for (int y = 0; y < rows; y++)
                {
                    grid.RowDefinitions.Add(new(GridLength.Auto));
                    for (int x = 0; x < columns.Length; x++)
                    {
                        Control cell;
                        if (table.Editable)
                        {
                            int row = y, col = x;
                            var value = Editor($"{table.Id}/{row}/{col}", false,
                                text => _document.SetCell(table.Id, row, col, text));
                            value.MaxLength = 2048;
                            value.MinWidth = 108;
                            value.PlaceholderText = table.ColumnTypes[x];
                            AutomationProperties.SetName(value, $"{columns[x]} · Row {y + 1}");
                            cell = value;
                        }
                        else cell = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, MinWidth = 42 };
                        cell.MaxWidth = 210;
                        Grid.SetRow(cell, y + 1);
                        Grid.SetColumn(cell, x);
                        grid.Children.Add(cell);
                        cells.Add(cell);
                    }
                }
            }
            for (int y = 0; y < rows; y++)
                for (int x = 0; x < columns.Length; x++)
                {
                    var value = table.Rows[y][x];
                    switch (cells[y * columns.Length + x])
                    {
                        case TextBox editor:
                            SyncEditor(editor, $"{table.Id}/{y}/{x}", value);
                            break;
                        case SelectableTextBlock text: text.Text = value; break;
                    }
                }
        }
        _bindings.Add((node.Id, Populate));
        return new ScrollViewer
        {
            Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 350
        };
    }

    private Control Chart(OpenUiNode node)
    {
        var values = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap };
        var details = Text("", "muted");
        var plot = new InteractivePlot(node, s => details.Text = s);
        var legend = new WrapPanel();
        _bindings.Add((node.Id, n =>
        {
            plot.Update(n);
            legend.Children.Clear();
            var labels = n.ChartType is "pie" or "donut" ? n.Categories : n.Series.Select(s => s.Name).ToArray();
            foreach (var (index, label) in labels.Index())
                legend.Children.Add(new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 0, 14, 4),
                    Children =
                    {
                        new Border { Background = InteractivePlot.ColorAt(index), Width = 10, Height = 10, CornerRadius = new(3) },
                        new TextBlock { Text = label, MaxWidth = 170, TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                });
            values.Text = string.Join('\n', n.Categories.Select((_, i) => InteractivePlot.Describe(n, i)));
        }));
        return new StackPanel
        {
            Spacing = 6, Children =
            {
                legend, plot, details, new Expander
                {
                    Header = "Chart values", Content = new ScrollViewer { MaxHeight = 240, Content = values },
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
                }
            }
        };
    }
}
