using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.Documents.Tests;

public sealed class WorkspaceDocumentTests : IDisposable
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("paw-documents-");
    private readonly ChatSpec chat = ChatSpec.Create("safe");
    private DocumentService Service(WorkspaceSecurityOptions? options = null) =>
        new(new WorkspaceService(root.FullName, false, options));

    private async Task<ToolBinding> Tool(string name) =>
        (await Service().BindToolsAsync(chat, Token)).Single(t => t.Definition.Name == name);

    public void Dispose() => root.Delete(true);

    [Theory]
    [InlineData("reports/notes.docx")]
    [InlineData("reports/notes.pdf")]
    [InlineData("reports/notes.pptx")]
    [InlineData("reports/notes.xlsx")]
    public async Task WorkspaceCreateVerifiesContentAndNeverReplacesSource(string path)
    {
        DocumentDraft draft = path.EndsWith(".xlsx") ? new("Status", Sheets: [new("Report", [["Day"], ["Friday"]])])
            : new("Status", "Friday");
        var service = Service();
        var result = await service.CreateAsync(path, draft, Token);
        var original = await File.ReadAllBytesAsync(Path.Combine(root.FullName, path), Token);
        Assert.Contains("Friday", result.Text);
        Assert.Equal(result, await service.ReadAsync(path, Token));
        await Assert.ThrowsAnyAsync<IOException>(() => service.CreateAsync(path, draft with { Title = "Other" }, Token));
        Assert.Equal(original, await File.ReadAllBytesAsync(Path.Combine(root.FullName, path), Token));
        Assert.Empty(root.EnumerateFiles("*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task TwoWritersRacingOnlyOneCanPublish()
    {
        async Task<string?> Attempt(string label)
        {
            try { return (await Service().CreateAsync("race.docx", new(label), Token)).Text; }
            catch (IOException) { return null; }
        }
        var results = await Task.WhenAll(Attempt("First"), Attempt("Second"));
        string winner = Assert.Single(results.OfType<string>());
        Assert.Equal(winner, (await Service().ReadAsync("race.docx", Token)).Text);
        Assert.Single(root.EnumerateFiles());
    }

    [Theory]
    [InlineData("../out.docx")]
    [InlineData("/tmp/out.pdf")]
    [InlineData("private/draft.docx")]
    [InlineData(".git/table.xlsx")]
    [InlineData("a/../clipped.docx")]
    public async Task CreationRejectsUnsafePaths(string path)
    {
        var service = Service(new(ProtectedPaths: ["private"]));
        DocumentDraft draft = path.EndsWith(".xlsx") ? new("Test", Sheets: [new("A", [["one"]])]) : new("Test");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.CreateAsync(path, draft, Token));
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task DeniedWorkspaceToolsCannotBeRestoredThroughDocuments()
    {
        await Service().CreateAsync("brief.docx", new("Existing"), Token);
        var restricted = Service(new(DeniedTools: ["read_file", "write_file"]));
        Assert.Empty(await restricted.BindToolsAsync(chat, Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => restricted.ReadAsync("brief.docx", Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => restricted.CreateAsync("new.docx", new("New"), Token));
    }

    [Fact]
    public async Task PolicyAppliesToExtractedTextAndAllDraftFields()
    {
        await Service().CreateAsync("private.docx", new("Report"), Token);
        var restricted = Service(new(DenyRules:
        [
            new("read", "read_file", "file_path", "private"),
            new("write", "write_file", "content", "confidential")
        ]));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => restricted.ReadAsync("private.docx", Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => restricted.CreateAsync("public.docx",
            new("Test", Sections: [new("Notes", "CONFIDENTIAL")]), Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => restricted.CreateAsync("sheet.xlsx",
            new("Test", Sheets: [new("Notes", [["Confidential"]])]), Token));
        Assert.Single(root.EnumerateFiles());
    }

    [Fact]
    public async Task WorkspaceRejectsCredentialsInsideCompressedText()
    {
        var bytes = await DocumentService.BuildAsync("notes.docx", new("Synthetic", "password = examplefixture"), Token);
        await File.WriteAllBytesAsync(Path.Combine(root.FullName, "notes.docx"), bytes, Token);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Service().ReadAsync("notes.docx", Token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => DocumentService.ExtractAttachmentAsync(
            new Attachment("notes.docx", "application/octet-stream", Convert.ToBase64String(bytes)), Token));
        var read = await Tool("read_document");
        var response = await read.Execute(new("q", "read_document", """{"file_path":"notes.docx"}"""), Token);
        Assert.True(response.IsError);
        Assert.DoesNotContain("examplefixture", response.Text);
    }

    [Fact]
    public async Task BindingsAreApprovalOnlyAndReadChunksPreserveUnicode()
    {
        var tools = await Service().BindToolsAsync(chat, Token);
        Assert.Equal(2, tools.Count);
        Assert.All(tools, tool => Assert.True(tool.Definition.RequiresApproval));
        var create = tools.Single(t => t.Definition.Name == "create_document");
        var read = tools.Single(t => t.Definition.Name == "read_document");
        var result = await create.Execute(new("a", "create_document",
            """{"file_path":"memo.docx","title":"A🌱B","sections":[{"heading":"Day","text":"Friday"}]}"""), Token);
        Assert.False(result.IsError, result.Text);
        Assert.Equal(Role.Tool, result.Role);
        Assert.Equal("a", result.ToolCallId);
        Assert.Equal("create_document", result.ToolName);
        var first = await read.Execute(new("b", "read_document", """{"file_path":"memo.docx","max_chars":2}"""), Token);
        Assert.False(first.IsError, first.Text);
        using var data = JsonDocument.Parse(first.Text);
        Assert.True(data.RootElement.GetProperty("untrusted").GetBoolean());
        Assert.Equal(1, data.RootElement.GetProperty("next_start").GetInt32());
        Assert.Equal("A", data.RootElement.GetProperty("text").GetString());
        var second = await read.Execute(new("c", "read_document", """{"file_path":"memo.docx","start":1}"""), Token);
        using var next = JsonDocument.Parse(second.Text);
        Assert.Equal("🌱B\nDay\nFriday", next.RootElement.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, next.RootElement.GetProperty("next_start").ValueKind);
    }

    [Theory]
    [InlineData("""{"file_path":"m.docx","title":"T","overwrite":true}""")]
    [InlineData("""{"file_path":"m.docx","title":"T","title":"X"}""")]
    [InlineData("""{"file_path":"m.docx","title":"T","sections":[null]}""")]
    [InlineData("""{"file_path":"m.docx","title":"T","text":null}""")]
    [InlineData("""{"file_path":"m.xlsx","title":"T","sheets":[]}""")]
    [InlineData("""{"file_path":"../m.docx","title":"T"}""")]
    [InlineData("""{"file_path":"m.docx","title":"T","text":"password=synthetic-secret"}""")]
    [InlineData("""{"file_path":"m.docx","title":"T","sections":[{"heading":"H"}]}""")]
    [InlineData("[]")]
    [InlineData("bad")]
    public async Task MalformedToolInputFailsClosed(string arguments)
    {
        var tool = await Tool("create_document");
        var response = await tool.Execute(new("id", "create_document", arguments), Token);
        Assert.True(response.IsError);
        Assert.Equal("id", response.ToolCallId);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task MismatchedBindingDoesNotWrite()
    {
        var tool = await Tool("create_document");
        var response = await tool.Execute(new("id", "read_document",
            """{"file_path":"m.docx","title":"Never"}"""), Token);
        Assert.True(response.IsError);
        Assert.Empty(root.EnumerateFileSystemInfos());
    }

    [Fact]
    public async Task CancellationPreservesWorkspaceAndPropagatesToAllEntryPoints()
    {
        var service = Service();
        var tool = await Tool("create_document");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CreateAsync("m.docx", new("T"), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ReadAsync("m.docx", cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DocumentService.ExtractAsync("m.pdf", [0], cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DocumentService.BuildAsync("m.docx", new("T"), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tool.Execute(new("a", "create_document", "{}"), cts.Token));
        Assert.Empty(root.EnumerateFileSystemInfos());
    }
}
