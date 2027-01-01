using Avalonia.Controls;
using QwenPaw.Checkpoints;
using QwenPaw.Documents;
using QwenPaw.Memory;
using QwenPaw.Workspace;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private string _folder = ".";

    private async Task WorkspaceAsync()
    {
        Add(Pair(Text(Loc.Format("ToolCatalog.Workspace", Agent.Name), "title"),
            ActionButton(Loc.Get("ToolCatalog.Refresh"), () => ReloadAsync())));
        switch (WorkspaceTabs("Files", "Persona", "Memory", "Checkpoints", "Tools", "Security", "Variables"))
        {
            case "Files": await FilesAsync(); break;
            case "Persona": await PersonaAsync(); break;
            case "Memory": await MemoryAsync(); break;
            case "Checkpoints": await CheckpointsAsync(); break;
            case "Tools": ToolPreferences(); break;
            case "Security": Security(); break;
            case "Variables": await VariablesAsync(); break;
        }
    }

    private async Task FilesAsync()
    {
        var workspace = Host.Workspace(_agentId);
        string Child(string name) => _folder == "." ? name : _folder + "/" + name;
        async Task OpenAsync(string path)
        {
            _folder = path;
            await LoadAsync();
        }
        var up = ActionButton("Up", () => OpenAsync(_folder.LastIndexOf('/') is > 0 and var i ? _folder[..i] : "."));
        up.IsEnabled = _folder != ".";
        var list = Stack();
        Add(Card(Pair(Text(_folder == "." ? "All files" : "All files / " + _folder.Replace("/", " / "), "section"), up),
            Row(ActionButton("New document", () => EditFileAsync(null), "primary"),
                ActionButton("New folder", async () =>
                {
                    if (await _shell.Actions.AskAsync("Create folder", "Folder name") is not { Length: > 0 } name) return;
                    workspace.CreateDirectory(Child(name.Trim()));
                    await ReloadAsync();
                }), ActionButton("Copy path", () => _shell.Actions.CopyAsync(Path.GetFullPath(_folder, workspace.Root))))), list);
        var entries = await Task.Run(() => workspace.ListFiles(_folder), Token);
        list.Children.Add(ListItems(entries, item =>
        {
            var label = item.IsDirectory ? "Folder" : $"{item.Size:N0} bytes";
            var details = Stack(Text(item.Name, "label"), Text($"{label} · {item.ModifiedAt.LocalDateTime:g}"));
            if (item.IsDirectory) return Card(Pair(details, ActionButton("Open", () => OpenAsync(item.Path))));
            return Card(Pair(details, Row(
                DocumentService.CanRead(item.Path)
                    ? ActionButton("Preview", () => PreviewDocumentAsync(item.Path))
                    : ActionButton("Edit", () => EditFileAsync(item.Path)),
                ActionButton("Save as", async () =>
                {
                    var bytes = await workspace.ReadBytesAsync(item.Path, Token);
                    if (await SavePathAsync("Save a copy", item.Name) is not { } target) return;
                    await File.WriteAllBytesAsync(target, bytes, Token);
                    _shell.Report("Copy saved.", false);
                }),
                ActionButton("Move", async () =>
                {
                    var path = await _shell.Actions.AskAsync("Move file", "Path in this workspace", item.Path);
                    if (string.IsNullOrWhiteSpace(path) || path == item.Path) return;
                    workspace.MoveFile(item.Path, path.Trim());
                    await ReloadAsync();
                }, "flat"),
                ActionButton("Delete", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Delete file?", item.Path, "Delete")) return;
                    workspace.DeleteFile(item.Path);
                    await ReloadAsync();
                }, "danger"))));
        }, "This folder is empty."));
    }

    private async Task EditFileAsync(string? path)
    {
        var workspace = Host.Workspace(_agentId);
        var file = Entry(path ?? (_folder == "." ? "" : _folder + "/"), "notes.md");
        file.IsReadOnly = path != null;
        var original = path == null ? null : await workspace.ReadTextAsync(path, Token);
        Token.ThrowIfCancellationRequested();
        var body = Entry(original, lines: 15);
        body.Classes.Add("code");
        var form = Stack(Field("Workspace path", file), Field("Text", body));
        if (!await WindowActions.DialogAsync(Owner, path == null ? "Create document" : "Edit document", form, "Save")) return;
        if (DocumentService.CanRead(Value(file)))
        {
            await PreserveAsync(body.Text, "Use Apps → Documents to create a PDF or Office document.");
            return;
        }
        if (!await workspace.WriteIfUnchangedAsync(Value(file), body.Text ?? "", original, Token))
        {
            await PreserveAsync(body.Text, "The file changed or already exists. Your draft was not saved.");
            return;
        }
        await ReloadAsync("Document saved.");
    }

    private async Task PreserveAsync(string? draft, string explanation)
    {
        var text = Entry(draft, lines: 10);
        text.IsReadOnly = true;
        if (await WindowActions.DialogAsync(Owner, "Review your draft", Stack(Text(explanation), text), "Save a copy"))
            await _shell.Actions.SaveAsync("draft.md", draft ?? "");
    }

    private async Task MemoryAsync()
    {
        var memory = Host.Memory(_agentId);
        var workspace = Host.Workspace(_agentId);
        var term = Entry(hint: "Search notes and digests");
        var matches = Stack();
        var notes = Stack();
        var setting = "memory-auto:" + _agentId;
        var capture = Toggle("Capture notes every five turns", Host.Store.Setting(setting) == "1");
        var backend = Host.PowerContext(_agentId);
        var remote = Host.RemoteMemory(_agentId);
        capture.IsVisible = backend == null && remote == null;
        capture.IsCheckedChanged += (_, _) => Host.Store.SetSetting(setting, capture.IsChecked == true ? "1" : null);
        Add(remote == null ? MemoryBackend(backend) : RemoteMemoryBackendCard(remote), Card(Text("Agent memory", "section"),
            Text("Search covers recorded notes and digests. Choose automatic recall separately under Persona."),
            Row(ActionButton("Edit core memory", () => EditNoteAsync(memory, "MEMORY.md")),
                ActionButton("New note", () => EditNoteAsync(memory, null)),
                ActionButton("Capture chat", async () =>
                {
                    if (_shell.Chat is not { } chat || chat.AgentId != _agentId)
                        throw new InvalidOperationException("Select a chat to capture first.");
                    var saved = await memory.CaptureAsync(chat, Host.Store.History(chat.Id), Token);
                    await ReloadAsync($"{saved.Count} memory notes written.");
                }),
                ActionButton("Daily digest", async () =>
                {
                    var day = Entry(DateTime.Now.ToString("yyyy-MM-dd"));
                    if (!await WindowActions.DialogAsync(Owner, "Create daily digest",
                        Stack(Text("This sends the selected day’s notes to " + Host.Provider(Agent.ProviderId).Name + "."),
                            Field("Day (yyyy-MM-dd)", day)), "Summarize")) return;
                    var date = DateOnly.ParseExact(Value(day), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                    var digest = await Host.Memory(_agentId, true).ConsolidateAsync(date, Token);
                    await ReloadAsync(digest == null ? "No digest was generated for that day." : $"Saved {digest.Path}.");
                }), ActionButton("Auto-Dream", AutoDreamAsync),
                ActionButton("Import papers", () => EditMemoryRoutineAsync(QwenPaw.Host.MemoryRoutineKind.Papers, false)),
                ActionButton("Import finance news", () => EditMemoryRoutineAsync(QwenPaw.Host.MemoryRoutineKind.Finance, false))), capture),
            Card(Pair(term, ActionButton("Search", async () =>
            {
                var hits = await memory.SearchAsync(Value(term), 25, cancellationToken: Token);
                matches.Children.Clear();
                if (memory.LastEmbeddingWarning is { } warning) matches.Children.Add(Text(warning));
                matches.Children.Add(ListItems(hits, hit => Stack(Pair(Text($"{hit.Name} · lines {hit.StartLine}–{hit.EndLine}", "label"),
                    ActionButton("Open", () => EditNoteAsync(memory, hit.Path))), Selectable(hit.Text)), "No matching notes."));
            }, "primary")), Text(memory.EmbeddingsEnabled
                ? "Semantic search sends queries and note passages to your embedding provider."
                : "Local keyword search · Configure semantic search in Models."), matches), notes);
        var files = await Task.Run(workspace.ListMemory, Token);
        var tags = await memory.TagsAsync(Token);
        if (tags.Count != 0) notes.Children.Add(Text(string.Join("   ", tags.Take(20).Select(t => $"#{t.Name} · {t.FileCount}"))));
        notes.Children.Add(ListItems(files, note => Card(Pair(Text(note.Path, "label"),
            ActionButton("Open", () => EditNoteAsync(memory, note.Path)))), "No memory notes yet."));
    }

    private async Task AutoDreamAsync()
    {
        var day = Entry(DateTime.Now.ToString("yyyy-MM-dd"));
        var hint = Entry(hint: "Optional focus");
        var model = Toggle("Use " + Host.Provider(Agent.ProviderId).Name + " to suggest changes", false);
        if (!await WindowActions.DialogAsync(Owner, "Auto-Dream",
            Stack(Text("Build lasting topics from daily notes. The original notes stay unchanged."),
                Field("Day (yyyy-MM-dd)", day), Field("Focus", hint), model,
                Text("Model suggestions send note excerpts and possible matches to the selected provider. Leave unchecked to use local rules.")),
            "Update topics")) return;
        var date = DateOnly.ParseExact(Value(day), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var report = await Host.Memory(_agentId, model.IsChecked == true).AutoDreamAsync(date, Optional(hint), Token);
        var result = Stack(Text($"{report.Changes.Count} changed · {report.Skipped} unchanged · {report.Failures.Count} failed"));
        foreach (var change in report.Changes)
            result.Children.Add(Card(Text($"{change.Action} · {change.Path}", "label"),
                Text($"{change.SourcePath} · {change.EvidenceCount} supporting notes")));
        foreach (var failure in report.Failures)
            result.Children.Add(Text($"{failure.SourcePath} · {failure.Error}"));
        await WindowActions.DialogAsync(Owner, "Topic updates", result, "Close");
        await ReloadAsync();
    }

    private async Task EditNoteAsync(MemoryService memory, string? path)
    {
        var note = path == null ? null : await memory.LoadAsync(path, Token);
        var file = Entry(path ?? "memory/", "memory/notes.md");
        file.IsReadOnly = path != null;
        var body = Entry(note?.Content, lines: 12);
        var form = Stack(Field("Markdown path", file), Field("Note", body));
        if (note != null)
        {
            var links = await memory.BacklinksAsync(note.Path, Token);
            if (links.Count > 0) form.Children.Add(Text("Linked from " + string.Join(", ", links)));
            if (note.Path.Split('/') is ["memory", _, var name] &&
                (name is "auto_fin.md" or "daily-paper-brief.md" || name.StartsWith("paper-", StringComparison.Ordinal)))
                form.Children.Add(ActionButton("Source evidence", async () =>
                {
                    var evidence = await memory.ResourceEvidenceAsync(note.Path, Token);
                    await WindowActions.DialogAsync((Window)TopLevel.GetTopLevel(form)!, "Source evidence",
                        ResourceEvidenceList(evidence), "Close");
                }));
            if (note.Path.Split('/') is ["digest", "personal" or "procedure" or "wiki", _])
                foreach (var source in await memory.DreamEvidenceAsync(note.Path, Token))
                    form.Children.Add(ActionButton($"{source.Action} · {source.Path}", async () =>
                    {
                        var evidence = await memory.ResolveDreamEvidenceAsync(note.Path, source.Path, Token);
                        await WindowActions.DialogAsync((Window)TopLevel.GetTopLevel(form)!, source.Name,
                            Selectable(evidence.Content), "Close");
                    }));
        }
        Token.ThrowIfCancellationRequested();
        if (!await WindowActions.DialogAsync(Owner, note == null ? "New note" : note.Name, form, "Save")) return;
        try { await memory.SaveAsync(Value(file), body.Text ?? "", note?.Revision, Token); }
        catch (MemoryConflictException ex) { await PreserveAsync(body.Text, ex.Message); return; }
        await ReloadAsync("Note saved.");
    }

    private async Task CheckpointsAsync()
    {
        var checkpoints = Host.Checkpoints(_agentId);
        var config = await checkpoints.GetOptionsAsync(Token);
        var automatic = Toggle("Save after each successful chat response", config.Automatic);
        var recent = Entry(config.KeepCount.ToString());
        var days = Entry(config.KeepDays.ToString());
        var recovery = Entry(config.PreRestoreDays.ToString());
        var maximum = Entry(config.MaxAutomatic.ToString());
        var list = Stack();
        Add(Card(Text("Workspace snapshots", "section"),
            Text("Save workspace files and the current chat position. Reopen a chat in a separate branch, or compare files before restoring."),
            Row(ActionButton("Take snapshot", async () =>
            {
                var title = await _shell.Actions.AskAsync("New checkpoint", "Name", $"Workspace · {DateTime.Now:g}");
                if (string.IsNullOrWhiteSpace(title)) return;
                var chat = _shell.Chat is { Channel: "console", Source: "chat" } current ? current.Id : null;
                await Host.SnapshotAsync(_agentId, title.Trim(), chat, Token);
                await ReloadAsync("Checkpoint saved.");
            }, "primary"), ActionButton("Refresh", () => ReloadAsync()))),
            Card(Text("Automatic checkpoints", "section"), automatic,
                new Expander
                {
                    Header = "Retention and cleanup",
                    Content = Stack(Columns(Field("Recent snapshots", recent), Field("Keep for days", days)),
                        Columns(Field("Recovery days", recovery), Field("Maximum automatic", maximum)),
                        Text("Cleanup keeps named snapshots and the active checkpoint. Reset removes all snapshots for this agent.", "muted"),
                        Row(ActionButton("Preview cleanup", () => CleanCheckpointsAsync(checkpoints, false)),
                            ActionButton("Preview reset", () => CleanCheckpointsAsync(checkpoints, true), "danger")))
                },
                ActionButton("Save checkpoint settings", async () =>
                {
                    await checkpoints.SetOptionsAsync(config with
                    {
                        Automatic = automatic.IsChecked == true, KeepCount = int.Parse(Value(recent)),
                        KeepDays = int.Parse(Value(days)), PreRestoreDays = int.Parse(Value(recovery)),
                        MaxAutomatic = int.Parse(Value(maximum))
                    }, Token);
                    await ReloadAsync("Checkpoint settings saved.");
                })), list);
        if (Host.CheckpointError(_agentId) is { } error)
            list.Children.Add(Text("Last automatic snapshot failed · " + error));
        var points = await checkpoints.TimelineAsync(200, Token);
        list.Children.Add(ListItems(points, point =>
        {
            var actions = Row(ActionButton("Compare files", () => CompareAsync(checkpoints, point.Info)));
            if (point.Conversation != null)
                actions.Children.Add(ActionButton("Reopen chat", async () =>
                {
                    var fork = await Host.ReopenCheckpointAsync(_agentId, point.Id, token: Token);
                    _shell.SelectChat(fork);
                }));
            return Card(Text($"#{point.Index} · {point.Name}" + (point.IsHead ? " · HEAD" : ""), "label"),
                Text($"{point.CreatedUtc.LocalDateTime:g} · {point.Kind} · {point.FileCount} files · {point.Bytes:N0} bytes"),
                actions);
        }, "No checkpoints yet."));
    }

    private async Task CleanCheckpointsAsync(WorkspaceCheckpoints checkpoints, bool reset)
    {
        var plan = reset ? await checkpoints.PreviewResetAsync(Token) :
            await checkpoints.PreviewCleanupAsync(cancellationToken: Token);
        if (!reset && plan.Remove.Count == 0) { _shell.Report("No checkpoints need cleanup.", false); return; }
        var body = Stack(Text($"Remove {plan.Remove.Count} checkpoints · {plan.Bytes:N0} bytes · keep {plan.Kept}"),
            Text(reset ? "Reset disables automatic snapshots. Workspace files and chats will stay in place." :
                "Workspace files and chats will stay in place."),
            ListItems(plan.Remove, e => Text($"{e.CreatedUtc.LocalDateTime:g} · {e.Name}"), "No snapshots to remove."));
        if (!await WindowActions.DialogAsync(Owner, reset ? "Reset checkpoint history" : "Clean up checkpoints",
            body, reset ? "Reset history" : "Remove listed snapshots")) return;
        var count = reset ? await checkpoints.ResetAsync(plan.Token, Token) :
            await checkpoints.ApplyCleanupAsync(plan.Token, cancellationToken: Token);
        await ReloadAsync($"Removed {count} checkpoints.");
    }

    private async Task CompareAsync(WorkspaceCheckpoints checkpoints, CheckpointInfo point)
    {
        var review = await checkpoints.PreviewRestoreAsync(point.Id, Token);
        var changes = review.Changes;
        if (changes.Count == 0) { _shell.Report("The workspace matches this checkpoint.", false); return; }
        var selected = new HashSet<FileChange>();
        var preview = ListItems(changes, change =>
        {
            var verb = change.Kind == FileChangeKind.Added ? "Delete" :
                change.Kind == FileChangeKind.Deleted ? "Recreate" : "Replace";
            var check = Toggle($"{verb}   {change.Path}", selected.Contains(change));
            check.IsCheckedChanged += (_, _) =>
            {
                if (check.IsChecked == true) selected.Add(change);
                else selected.Remove(change);
            };
            return check;
        }, "");
        Token.ThrowIfCancellationRequested();
        if (!await WindowActions.DialogAsync(Owner, "Restore selected files",
            Stack(Text($"Changes to return to {point.Name}"), preview), "Restore selected")) return;
        if (selected.Count == 0) return;
        var deletes = selected.Count(c => c.Kind == FileChangeKind.Added);
        if (deletes > 0 && !await _shell.Actions.ConfirmAsync("Delete selected files?",
            $"{deletes} selected files did not exist in this checkpoint. A recovery snapshot will be saved.", "Delete and restore")) return;
        var recovery = await checkpoints.RestoreSelectedAsync(review, selected.Select(c => c.Path), deletes > 0, Token);
        await ReloadAsync($"Restored {selected.Count} files. Recovery checkpoint saved at {recovery.CreatedUtc.LocalDateTime:t}.");
    }
}
