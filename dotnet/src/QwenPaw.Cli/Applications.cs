using System.Globalization;
using System.Text.Json;
using QwenPaw.Data;
using QwenPaw.Documents;
using QwenPaw.Host;
using QwenPaw.Kanban;
using QwenPaw.Runtime;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task DocumentsAsync(string[] args)
    {
        using var lease = WorkspaceLease.Acquire(host.Root, agentId);
        var documents = host.Documents(agentId);
        if (args is ["tools", "on" or "off"]) host.EnableDocumentTools(agentId, args[1] == "on");
        switch (args)
        {
            case [] or ["tools", "on" or "off"]:
                Json(new { enabled = host.DocumentToolsEnabled(agentId), formats = new[] { "pdf", "docx", "xlsx", "pptx" } });
                break;
            case ["read", var path]:
                Json(await documents.ReadAsync(path, token));
                break;
            case ["create", var path, var title, var text]:
                Json(await documents.CreateAsync(path, new(title, text), token));
                break;
            case ["draft", var path, var source]:
                if (new FileInfo(source).Length > 4 * 1024 * 1024) throw new InvalidDataException("Draft exceeds 4 MiB.");
                var draft = JsonSerializer.Deserialize<DocumentDraft>(await File.ReadAllTextAsync(source, token), PawHost.Json)
                    ?? throw new InvalidDataException("Check the draft JSON.");
                Json(await documents.CreateAsync(path, draft, token));
                break;
            default: throw new ArgumentException("See qwenpaw help for document commands.");
        }
    }

    private async Task AnalyzeAsync(string[] args)
    {
        var data = host.Data(agentId);
        switch (args)
        {
            case [] or ["list"]: Json(await data.ListAsync(token)); break;
            case ["tables", var db]: Json(await data.ListTablesAsync(db, token)); break;
            case ["csv", var id, var source]:
                Json(await data.ImportCsvAsync(id, source, cancellationToken: token));
                break;
            case ["sqlite", var id, var source, .. var tables] when tables.Length > 0:
                Json(await data.ImportSqliteAsync(id, source, tables, cancellationToken: token));
                break;
            case ["show", var id]: Json(await data.DescribeAsync(id, token)); break;
            case ["query", var id, var sql, .. var options] when options.Length <= 1:
                var limit = options.Length == 0 ? 100 : int.Parse(options[0], CultureInfo.InvariantCulture);
                Json(await data.QueryAsync(id, sql, limit, token));
                break;
            case ["history", var id]: Json(await data.HistoryAsync(id, token)); break;
            case ["result", var id, var trace]: Json(await data.GetResultAsync(id, trace, token)); break;
            case ["export", var id, var trace, var kind, var destination, .. var labels] when labels.Length is 0 or 2:
                var artifact = await data.ExportAsync(id, trace, Enum.Parse<DataFormat>(kind, true),
                    labels.ElementAtOrDefault(0), labels.ElementAtOrDefault(1), token);
                await using (var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await output.WriteAsync(artifact.Content, token);
                Json(new { file = Path.GetFullPath(destination), artifact.MediaType, bytes = artifact.Content.Length });
                break;
            case ["link", var chat, .. var ids] when ids.Length > 0:
                await host.SelectDataAsync(OwnedChat(chat).Id, ids, token);
                Json(host.SelectedData(chat));
                break;
            case ["selected", var chat]: Json(host.SelectedData(OwnedChat(chat).Id)); break;
            case ["unlink", var chat]: await host.SelectDataAsync(OwnedChat(chat).Id, [], token); break;
            case ["remove", var id, "--confirm"]: await data.RemoveAsync(id, token); break;
            default: throw new ArgumentException("See qwenpaw help for data commands.");
        }
    }

    private async Task BoardAsync(string[] args)
    {
        var board = host.Board;
        switch (args)
        {
            case [] or ["list"]: Json(board.Columns()); break;
            case ["agents"]: Json(board.Agents()); break;
            case ["show", var id]: Json(board.Progress(id)); break;
            case ["add", var title, .. var more] when more.Length <= 1:
                Json(board.Create(title, more.FirstOrDefault() ?? ""));
                break;
            case ["edit", var id, var title, .. var more] when more.Length <= 1:
                var card = board.Get(id);
                Json(board.Edit(id, title, more.FirstOrDefault() ?? card.Description, expectedRevision: card.Revision));
                break;
            case ["assign", var id, var name]: Json(board.Assign(id, name == "none" ? null : name)); break;
            case ["move", var id, var column]: Json(board.Move(id, Enum.Parse<KanbanColumn>(column, true))); break;
            case ["due", var id, var instant]:
                Json(board.Schedule(id, instant == "none" ? null : DateTimeOffset.Parse(instant, CultureInfo.InvariantCulture)));
                break;
            case ["run", var id]:
                var before = board.Get(id);
                if (before.Column == KanbanColumn.InProgress) throw new InvalidOperationException("This card is already running.");
                var started = board.Run(id, before.Revision);
                if (started.Column != KanbanColumn.InProgress) { Json(started); break; }
                try
                {
                    var presented = new HashSet<string>();
                    await foreach (var frame in board.WatchAsync(id, token))
                        if (frame.Approval is { } approval && presented.Add(approval.Id))
                            await DecideBoardAsync(id, approval);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    if (board.Get(id) is { Column: KanbanColumn.InProgress } current && current.RunId == started.RunId)
                        await board.CancelAsync(id, CancellationToken.None, current.Revision);
                    throw;
                }
                Json(board.Progress(id));
                break;
            case ["result", var id]: Json(board.Result(id)); break;
            case ["cancel", var id]: Json(await board.CancelAsync(id, token)); break;
            case ["delete", var id, "--confirm"]: board.Delete(id); break;
            case ["import", var file, .. var confirm] when confirm is [] or ["--confirm"]:
                if (new FileInfo(file).Length > 4 * 1024 * 1024) throw new InvalidDataException("Board file exceeds 4 MiB.");
                var preview = board.PreviewUpstream(await File.ReadAllTextAsync(file, token));
                if (confirm.Length == 0) Json(preview.Cards);
                else Json(new { imported = board.Import(preview) });
                break;
            case ["serve"]:
                Console.Error.WriteLine("Dispatching queued cards. Press Ctrl+C to stop this host.");
                host.SetBoardDispatch(true);
                using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500)))
                {
                    while (await timer.WaitForNextTickAsync(token))
                        foreach (var (id, approval) in board.Approvals()) await DecideBoardAsync(id, approval);
                }
                break;
            default: throw new ArgumentException("See qwenpaw help for board commands.");
        }
    }

    private async Task DecideBoardAsync(string id, ToolApproval approval)
    {
        bool allow = false;
        if (!Console.IsInputRedirected)
        {
            Console.Error.WriteLine($"{id} · {Clean(approval.AgentId)} · {Clean(approval.Call.Name)}");
            Console.Error.WriteLine(Clean(approval.Call.Arguments));
            if (approval.Warning != null) Console.Error.WriteLine(Clean(approval.Warning));
            Console.Error.Write($"Allow once before {approval.ExpiresAt.ToLocalTime():T}? [y/N] ");
            var input = await Console.In.ReadLineAsync(token);
            allow = input?.Trim() is "y" or "Y" or "yes";
        }
        host.Board.Decide(id, approval, allow);
    }
}
