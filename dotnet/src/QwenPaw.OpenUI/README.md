# Native OpenUI answers

`QwenPaw.OpenUI` is a .NET 11 library with no package or UI dependencies. It parses the bundled [QwenPaw OpenUI seed](../../../plugins/bundle/qwenpaw-openui/examples/seeds.openui) and implements a bounded subset of the plugin's answer format. Each completed answer block has its own local state.

## Host contract

1. Advertise the native subset with `OpenUiParser.Instructions` when the user has enabled interactive answers. Keep ordinary replies available.
2. Run `OpenUiParser.SplitMarkdown(answer)` on a completed assistant message. Each `OpenUiSegment` contains `IsOpenUi` and `Text`. The latter contains either the fence body or unchanged surrounding Markdown. An outer four-backtick example, unrelated code fence, oversized block or unfinished fence stays inert.
3. For each active body call `OpenUiParser.TryParse(text, out var document, out var error)`. On failure show the body as plain code. `Parse` throws `OpenUiException` instead. Keep a separate document for each message and block. Discard its edits when the answer is replaced.
4. Render `document.Root` recursively as native controls. Keep every generated string, including code, Markdown, HTML and URL cells, as plain text. Never resolve a string as markup, a link, a file, a command or a data source.
5. Apply edits by node ID on one UI thread. Reconcile from the new root after successful changes. Suppress change events while refreshing control values and preserve focus and selected tabs by ID. A rejected edit throws `OpenUiException` and leaves the prior snapshot intact.
6. Only a deliberate user click should call `document.Activate(id)`. A non-null result is **an editable draft**. Show all its content in the composer, including the JSON, and require a separate user send gesture. Preserve any previous unsent message. Local actions return null. Activation never invokes a callback or sends data.

```csharp
using QwenPaw.OpenUI;

var block = OpenUiParser.Parse("""
    root = Stack([input, summary, review])
    $seeds = [5]
    input = Slider("seeds", "continuous", 1, 20, 1, [5], "Seeds", {}, $seeds)
    summary = TextContent("Total Runs: " + ($seeds[0] * 7))
    review = Button("Continue", @ToAssistant("Use " + $seeds[0] + " seeds"))
    """);

var controls = block.Root.Children;
block.SetNumber(controls[0].Id, 8);
var total = block.Root.Children[1].Text; // Total Runs: 56
// In the Continue button's click handler
string? draft = block.Activate(controls[2].Id); // Use 8 seeds
```

## Public model

`OpenUiDocument.Root` is an immutable `OpenUiNode` snapshot. Its `Id` identifies an occurrence within the document, even when a named component appears twice. `Kind` is an `OpenUiKind`. `Children` is in display order. A form displays its fields followed by its buttons. Labelled controls, tabs and buttons use `Label`. Text, code and headings use `Text`. `Name` is the declared field, tab or form key.

| Node data | Local operation |
| --- | --- |
| `Value`, `Placeholder`, `Required`, `Disabled` | `SetValue(id, text)` for text, date, single choice or invariant numeric text |
| `Number`, `Min`, `Max`, `Step` | `SetNumber(id, number)` for a number input or single-handle slider |
| `Checked` | `SetChecked(id, flag)` for a switch or checkbox |
| `Options` of `OpenUiChoice(Value, Label)` and `Selected` | `SetValues(id, selectedKeys)` for checkbox groups |
| `Columns`, `Rows`, `Editable`, `ColumnTypes` | `SetCell(id, row, column, text)` with zero-based indices for an enabled editable table |
| `ChartType`, `Categories` and `Series` of `OpenUiSeries(Name, Values)` | Read-only numeric data. Each series has one value per category |
| `Button` | `Activate(id)` prepares a draft or performs an explicit local change |

`Reset()` restores all initial field, table and state values. Public snapshots expose read-only collections.

## Supported declarations

Use one `root` and optional named definitions separated by newlines. Forward references, double-quoted JSON strings, decimal numbers, Boolean values, nulls, arrays and objects are supported. Data expressions include numeric array indexing, arithmetic, string concatenation and the fixed functions `@Sum`, `@Min`, `@Max`, `@Average`, `@Count`, `@Length` and `@Round`. Independent initial `$variables` can hold scalars, flat arrays and bounded editable rows. A final `$variable` argument binds a control to shared state within that block.

```openui-lang
root = Form("registration", buttons, [field, color, newsletter])
buttons = Buttons([Button("Draft", @ToAssistant("Register", {source:"registration"}))])
field = FormControl("Name", Input("name", "Your name"), true)
color = Select("color", [Option("blue","Blue"), Option("green","Green")])
newsletter = Checkbox("newsletter", "Receive updates", false)
```

`Form(name, buttons, fields)` uses its second argument for buttons. Only enabled fields within the clicked button's form enter the visible `form` object. An explicit second argument to `@ToAssistant` adds `context`. No local state or sibling form is included implicitly. Required fields are checked on submission. Avoid sensitive data. Password and hidden input types are unsupported.

`Action([@Set($n, $n + 1), @ToAssistant("Count " + $n)])` applies local changes in order. `@Reset($n)` restores one variable and `@Reset()` restores the block. Multiple messages in one action become one draft separated by blank lines. Failed chains leave all prior values intact.

```openui-lang
root = Card([Heading("Plan"), edit, table, chart, review])
$rows = [["Reading",3],["Notes",2]]
edit = EditableTable("plan", [{key:"item",header:"Item"},{key:"hours",type:"number",header:"Hours"}], $rows)
table = Table(["Item","Hours"], $rows)
chart = BarChart([$rows[0][0],$rows[1][0]], [Series("Hours", [$rows[0][1],$rows[1][1]])])
review = Button("Review", @ToAssistant("Review changes", {plan:$rows}))
```

Changing an hours cell in this example refreshes both the summary and the chart. Static tables also accept `Table([Col("Item", ["A","B"]), Col("Hours", [2,3])])`. Editable columns support inert text and URL strings, numbers, ISO dates, Boolean values and selections from declared options. The host can use plain text editors for all cell types. Editing preserves row IDs and order for rows in the upstream `{id:"1",values:["Reading",3]}` format. The library provides no row insertion, deletion or external data source.

Charts support bar, line, area, pie, donut, scatter and radar data. `PieChart([PieSlice("A", 2), PieSlice("B", 3)])` is also supported. The host chooses how to draw each series. Horizontal bars use the same normalized data as other bars.

## Limits and differences

- A message is split up to 1,048,576 UTF-16 characters and 16 complete blocks. The body limit is 65,536 characters. Each block supports 256 definitions, 4,096 syntax nodes, 32 levels of parsed nesting, 64 levels after references and 256 rendered components. Expansion has independent work and character budgets.
- A field accepts up to 4,096 characters. A cell accepts 2,048. Tables allow 100 rows and 16 columns. Charts allow 100 categories and eight series. Button chains allow eight actions. Drafts are limited to 16,384 characters.
- This is a fixed native subset. It does not provide the full React catalog, streaming previews, syntax highlighting, arbitrary styling or multi-handle sliders. Unknown calls, cycles, invalid bindings and unsupported data shapes fail closed. Use ordinary code display as fallback.
- The parser has no browser, network, script engine, dynamic code evaluation or external action API. It rejects `@OpenUrl`, `Query`, `Mutation`, `@Run` and unregistered calls. No state persists across sessions.

Run the fixture suite from the repository root with `dotnet test dotnet/tests/QwenPaw.OpenUI.Tests -c Release`. After restoring the test dependencies, add `--no-restore` for offline runs.
