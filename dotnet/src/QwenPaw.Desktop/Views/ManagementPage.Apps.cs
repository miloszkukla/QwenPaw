using Avalonia.Controls;
using QwenPaw.Documents;
using QwenPaw.Runtime;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task AppsAsync()
    {
        Add(Pair(Text("Apps", "title"), ActionButton("Refresh", () => LoadAsync())));
        switch (Tabs("Board", "Agent queues", "Data", "Documents", "Cloud plans"))
        {
            case "Board": Board(); break;
            case "Agent queues": AgentQueues(); break;
            case "Data": await AnalysisAsync(); break;
            case "Documents": await DocumentsAsync(); break;
            case "Cloud plans": CloudPlanning(); break;
        }
    }

    private async Task DocumentsAsync()
    {
        var tools = Toggle("Offer document tools to " + Agent.Name, Host.DocumentToolsEnabled(_agentId));
        tools.IsCheckedChanged += (_, _) => Host.EnableDocumentTools(_agentId, tools.IsChecked == true);
        Add(Card(Text("Documents", "section"),
            Text("Create and preview PDF, DOCX, PPTX and XLSX files in this agent’s workspace. Chat attachments send extracted text. Scanned pages need OCR."),
            Row(ActionButton("Create document", CreateDocumentAsync, "primary"),
                ActionButton("Import file", ImportDocumentAsync)),
            tools, Text("The agent must ask before reading or creating documents with these tools.")));
        var workspace = Host.Workspace(_agentId);
        var documents = await Task.Run(() => workspace.ListFiles(".", true).Where(f => !f.IsDirectory &&
            DocumentService.CanRead(f.Name)).OrderByDescending(f => f.ModifiedAt).ToArray(), Token);
        if (_tab != "Documents") return;
        Add(ListItems(documents, file => Card(Pair(Stack(Text(file.Name, "section"), Text(file.Path),
            Text($"{file.Size:N0} bytes · {file.ModifiedAt.LocalDateTime:g}")),
            Row(ActionButton("Preview", () => PreviewDocumentAsync(file.Path)),
                ActionButton("Save as", async () =>
                {
                    if (await SavePathAsync("Save a copy", file.Name) is not { } target) return;
                    await File.WriteAllBytesAsync(target, await workspace.ReadBytesAsync(file.Path, Token), Token);
                })))), "No documents in this workspace."));
    }

    private async Task CreateDocumentAsync()
    {
        var file = Entry("report.docx");
        var title = Entry(hint: "Document title");
        var text = Entry(lines: 10);
        var form = Stack(Field("New workspace file", file), Text("Use .pdf, .docx, .pptx or .xlsx."),
            Field("Title", title), Field("Content", text), Text("For a workbook, paste rows with tabs between columns."));
        if (!await WindowActions.DialogAsync(Owner, "Create document", form, "Create")) return;
        var name = Value(file);
        var draft = name.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase)
            ? new DocumentDraft(Value(title), Sheets: [new("Sheet1",
                (text.Text ?? "").ReplaceLineEndings("\n").TrimEnd('\n').Split('\n').Select(line => line.Split('\t')).ToArray())])
            : new DocumentDraft(Value(title), text.Text ?? "");
        try
        {
            using var lease = WorkspaceLease.Acquire(Host.Root, _agentId);
            await Host.Documents(_agentId).CreateAsync(name, draft, Token);
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidDataException or UnauthorizedAccessException)
        {
            await PreserveAsync(text.Text, ex.Message);
            return;
        }
        await ReloadAsync("Created " + name);
    }

    private async Task ImportDocumentAsync()
    {
        if (await PickPathAsync("Choose a PDF or Office document") is not { } source) return;
        var file = Path.GetFileName(source);
        if (!DocumentService.CanRead(file) || new FileInfo(source).Length > DocumentService.MaxInputBytes)
            throw new InvalidDataException("Choose a PDF, DOCX, XLSX or PPTX file up to 16 MiB.");
        var bytes = await File.ReadAllBytesAsync(source, Token);
        var document = await DocumentService.ExtractAsync(file, bytes, Token);
        if (!await WindowActions.DialogAsync(Owner, "Import " + file, DocumentPreview(document), "Copy to workspace")) return;
        using var lease = WorkspaceLease.Acquire(Host.Root, _agentId);
        await Host.Workspace(_agentId).CreateBytesAsync(file, bytes, Token);
        await ReloadAsync("Imported " + file);
    }

    private async Task PreviewDocumentAsync(string path)
    {
        var document = await Host.Documents(_agentId).ReadAsync(path, Token);
        if (!Token.IsCancellationRequested)
            await WindowActions.DialogAsync(Owner, document.Name, DocumentPreview(document), "Close");
    }

    private static Control DocumentPreview(DocumentText document) =>
        Stack(Text($"Pages or sheets · {document.Pages:N0}    Characters · {document.Text.Length:N0}" +
            (document.Truncated ? " · Preview truncated" : "")), Selectable(document.Text));
}
