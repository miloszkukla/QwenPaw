using System.Text;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using QwenPaw.Creator;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private string? _creatorId;

    private async Task CreatorAsync()
    {
        var creator = Host.Creator(_agentId);
        if (_creatorId == null)
        {
            Add(Pair(Text("Creator projects", "title"), ActionButton("New project", async () =>
            {
                var name = Entry(hint: "Project name");
                var goal = Entry(hint: "Describe the audience and the result you want.", lines: 4);
                var mode = Select(["Editing", "General", "Short drama"], "Editing");
                var size = Select(["Landscape · 1280 × 720", "Portrait · 720 × 1280", "Square · 1080 × 1080"],
                    "Landscape · 1280 × 720");
                if (!await WindowActions.DialogAsync(Owner, "New Creator project", Stack(Field("Name", name),
                    Field("Goal", goal), Field("Project mode", mode), Field("Canvas", size)), "Create")) return;
                var (width, height) = size.SelectedIndex switch { 1 => (720, 1280), 2 => (1080, 1080), _ => (1280, 720) };
                var created = await creator.CreateAsync(Value(name), Value(goal), (CreatorMode)mode.SelectedIndex, width, height, Token);
                await ShowProjectAsync(created.Id);
            }, "primary")));
            var projects = await creator.ListAsync(Token);
            Add(Text("Write a script, assemble a timeline and review proposed changes before export."),
                ListItems(projects, project => Card(Pair(Stack(Text(project.Name, "section"),
                    Text($"{project.Mode} · {project.AssetCount} asset{(project.AssetCount == 1 ? "" : "s")} · {project.DurationMs / 1000d:0.#}s · v{project.Version}" +
                        (project.PendingCount == 0 ? "" : $" · {project.PendingCount} pending"))),
                    ActionButton("Open project", () => ShowProjectAsync(project.Id)))),
                    "Create a project to start. Source files are copied into a private project library."));
            return;
        }

        var p = await creator.GetAsync(_creatorId, Token);
        var chat = _shell.Chat;
        bool linked = chat != null && Host.CreatorProject(chat) == p.Id;
        var link = ActionButton(linked ? "Unlink chat" : "Link to chat", async () =>
        {
            if (linked)
            {
                await Host.LinkCreatorAsync(chat!.Id, null, Token);
                await ReloadAsync("Creator tools removed from this chat.");
                return;
            }
            bool create = chat == null || chat.Archived || chat.Channel != "console";
            var label = create ? "a new conversation" : "“" + chat!.Name + "”";
            if (!await _shell.Actions.ConfirmAsync("Link this project?",
                $"Allow {label} to request the script, selected assets and edits for {p.Name}? Each call needs approval.",
                "Link to chat")) return;
            var target = create ? Host.CreateChat(_agentId, p.Name) : chat!;
            await Host.LinkCreatorAsync(target.Id, p.Id, Token);
            _shell.SelectChat(target);
            _shell.Report("Project linked. Use Tools on to request a draft or proposed edits.", false);
        });
        Add(Row(ActionButton("All projects", () => ShowProjectAsync(null), "flat"), link,
                ActionButton("Refresh", () => ReloadAsync())),
            Pair(Stack(Text(p.Name, "title"), Text($"{p.Width} × {p.Height} · {p.DurationMs / 1000d:0.#}s · Version {p.Version}")),
                ActionButton("Export", () => ExportCreatorAsync(creator, p), "primary")));
        switch (Tabs("Script", "Assets", "Timeline", "Review", "Versions"))
        {
            case "Script":
                Add(Card(Pair(Text("Project goal", "section"), ActionButton("Edit project", () => EditScriptAsync(creator, p))),
                    Selectable(p.Goal)), Card(Text("Script", "section"),
                    p.Script.Length == 0 ? Text("Write your script here or link a chat to ask for a draft.") : Selectable(p.Script)));
                break;
            case "Assets": Assets(creator, p); break;
            case "Timeline": Timeline(creator, p); break;
            case "Review": Proposals(creator, p); break;
            case "Versions": Versions(creator, p); break;
        }
    }

    private async Task ShowProjectAsync(string? id)
    {
        _creatorId = id;
        _tab = null;
        await ReloadAsync();
        _scroll.ScrollToHome();
    }

    private async Task EditScriptAsync(CreatorService creator, CreatorProject project)
    {
        var name = Entry(project.Name);
        var goal = Entry(project.Goal, lines: 3);
        var script = Entry(project.Script, lines: 11);
        if (!await WindowActions.DialogAsync(Owner, "Edit project", Stack(Field("Name", name), Field("Goal", goal),
            Field("Script", script)), "Save")) return;
        try
        {
            await creator.ApplyAsync(project.Id, new(Name: Value(name), Goal: Value(goal), Script: script.Text ?? ""),
                project.Version, Token);
        }
        catch (InvalidOperationException ex) { await PreserveAsync(script.Text, ex.Message); return; }
        await ReloadAsync("Project saved.");
    }

    private void Assets(CreatorService creator, CreatorProject p)
    {
        Add(Pair(Text("Only selected sources are available to the linked agent. Each import is limited to 32 MiB."),
            Row(GenerateControls(p), ActionButton("Import asset", async () =>
            {
                if (await PickPathAsync("Add a source file") is not { } path) return;
                await using var file = File.OpenRead(path);
                if (file.Length is <= 0 or > 32 * 1024 * 1024) throw new ArgumentException("Choose a file up to 32 MiB.");
                var data = new byte[file.Length];
                await file.ReadExactlyAsync(data, Token);
                await creator.AddAssetAsync(p.Id, Path.GetFileName(path), data, Token);
                await ReloadAsync("Source imported and selected.");
            }, "primary"))));
        Add(ListItems(p.Assets, asset =>
        {
            var selected = p.SelectedAssetIds.Contains(asset.Id);
            var actions = Row(ActionButton(selected ? "Selected" : "Select", async () =>
            {
                var selection = selected ? p.SelectedAssetIds.Where(id => id != asset.Id) : p.SelectedAssetIds.Append(asset.Id);
                await creator.SelectAsync(p.Id, selection.ToArray(), Token);
                await ReloadAsync();
            }, selected ? "active" : null));
            if (asset.Kind is CreatorAssetKind.Image or CreatorAssetKind.Document)
                actions.Children.Add(ActionButton("Preview", async () =>
                {
                    var bytes = await creator.ReadAssetAsync(p.Id, asset.Id, Token);
                    if (asset.Kind == CreatorAssetKind.Document)
                        await WindowActions.DialogAsync(Owner, asset.Name, Selectable(Encoding.UTF8.GetString(bytes)), "Close");
                    else
                    {
                        using var bitmap = await Task.Run(() => Bitmap.DecodeToWidth(new MemoryStream(bytes), 460), Token);
                        await WindowActions.DialogAsync(Owner, asset.Name, new Image
                        {
                            Source = bitmap, Stretch = Stretch.Uniform, MaxHeight = 440
                        }, "Close");
                    }
                }));
            return Card(Pair(Stack(Text(asset.Name, "label"), Text($"{asset.Kind} · {asset.Size / 1024d:N1} KiB")), actions));
        }, "Add an image, video, audio file, Markdown document or subtitle file."));
    }

    private async Task ExportCreatorAsync(CreatorService creator, CreatorProject project)
    {
        var output = Select(["Project bundle (.zip)", "Timeline (.json)", "Subtitles (.srt)", "Video (.mp4)"], "Project bundle (.zip)");
        var executable = Entry(hint: "Absolute path to FFmpeg");
        var program = Stack(PathField("Trusted FFmpeg executable", executable),
            Text("FFprobe must be installed beside FFmpeg. Use trusted media files."));
        program.IsVisible = false;
        output.SelectionChanged += (_, _) => program.IsVisible = output.SelectedIndex == (int)CreatorExportFormat.Video;
        if (!await WindowActions.DialogAsync(Owner, "Export project",
            Stack(Field("Format", output), program, Text("Only the approved project version is exported.")), "Prepare")) return;
        var format = (CreatorExportFormat)output.SelectedIndex;
        if (format == CreatorExportFormat.Video) creator = Host.Creator(_agentId, Value(executable));
        var export = await creator.ExportAsync(project.Id, format, Token);
        if (await SavePathAsync("Save export", export.Name) is not { } path) return;
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await file.WriteAsync(export.Data, Token);
        _shell.Report($"Exported version {export.Version} to {Path.GetFileName(path)}.", false);
    }
}
