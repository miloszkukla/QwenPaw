using System.Globalization;
using Avalonia.Controls;
using QwenPaw.Creator;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private static string AssetName(CreatorProject p, string id) => p.Assets.First(a => a.Id == id).Name;

    private void Timeline(CreatorService creator, CreatorProject p)
    {
        var add = ActionButton("Add shot", () => EditShotAsync(creator, p, p.Timeline.Length), "primary");
        add.IsEnabled = p.Assets.Any(a => a.Kind is CreatorAssetKind.Video or CreatorAssetKind.Image);
        var count = p.Timeline.Length == 1 ? "1 shot" : $"{p.Timeline.Length} shots";
        Add(Pair(Text($"{count} · {p.DurationMs / 1000d:0.###} seconds", "section"), add));
        Add(ListItems(Enumerable.Range(0, p.Timeline.Length).ToArray(), index =>
        {
            var clip = p.Timeline[index];
            var start = p.Timeline.Take(index).Sum(c => c.DurationMs) / 1000d;
            string source = AssetName(p, clip.AssetId);
            var up = ActionButton("Earlier", () => MoveShotAsync(creator, p, index, -1));
            up.IsEnabled = index > 0;
            var down = ActionButton("Later", () => MoveShotAsync(creator, p, index, 1));
            down.IsEnabled = index < p.Timeline.Length - 1;
            return Card(Pair(Text($"{index + 1}. {source}", "section"), Text($"{start:0.###}–{start + clip.DurationMs / 1000d:0.###} s")),
                Text(ShotDetail(p, clip)), Row(ActionButton("Edit", () => EditShotAsync(creator, p, index)), up, down,
                    ActionButton("Remove", async () =>
                    {
                        if (!await _shell.Actions.ConfirmAsync("Remove shot?", source, "Remove")) return;
                        await SaveTimelineAsync(creator, p, p.Timeline.Where((_, i) => i != index));
                    }, "danger")));
        }, add.IsEnabled ? "Add the first shot to your timeline." : "Import an image or video in Assets to add a shot."));
    }

    private static string ShotDetail(CreatorProject p, CreatorClip clip)
    {
        var audio = clip.AudioAssetId is { } id
            ? AssetName(p, id) + $" from {clip.AudioStartMs / 1000d:0.###}s"
            : clip.Mute ? "Muted" : "Original audio";
        return string.Join("\n", new[] { $"{clip.DurationMs / 1000d:0.###}s from {clip.StartMs / 1000d:0.###}s · {audio}",
            clip.Shot, clip.Caption }.Where(s => !string.IsNullOrWhiteSpace(s)));
    }

    private Task MoveShotAsync(CreatorService creator, CreatorProject p, int index, int delta)
    {
        var clips = p.Timeline.ToArray();
        (clips[index], clips[index + delta]) = (clips[index + delta], clips[index]);
        return SaveTimelineAsync(creator, p, clips);
    }

    private async Task SaveTimelineAsync(CreatorService creator, CreatorProject p, IEnumerable<CreatorClip> clips)
    {
        await creator.ApplyAsync(p.Id, new(Timeline: clips.ToArray()), p.Version, Token);
        await ReloadAsync("Timeline saved.");
    }

    private async Task EditShotAsync(CreatorService creator, CreatorProject p, int index)
    {
        var visuals = p.Assets.Where(a => a.Kind is CreatorAssetKind.Video or CreatorAssetKind.Image).ToList();
        var audio = p.Assets.Where(a => a.Kind == CreatorAssetKind.Audio).ToList();
        var clip = index < p.Timeline.Length ? p.Timeline[index] : new CreatorClip(visuals[0].Id, 3000);
        static string Label(CreatorAsset a, int i) => $"{i + 1}. {a.Name}";
        var media = visuals.Select(Label).ToArray();
        var source = Select(media, media[visuals.FindIndex(a => a.Id == clip.AssetId)]);
        string[] tracks = ["Source audio", "Mute", .. audio.Select(Label)];
        var track = Select(tracks, tracks[clip.AudioAssetId == null ? clip.Mute ? 1 : 0 :
            audio.FindIndex(a => a.Id == clip.AudioAssetId) + 2]);
        var duration = Entry(clip.DurationMs.ToString(CultureInfo.InvariantCulture));
        var start = Entry(clip.StartMs.ToString(CultureInfo.InvariantCulture));
        var audioStart = Entry(clip.AudioStartMs.ToString(CultureInfo.InvariantCulture));
        var caption = Entry(clip.Caption, "Optional subtitle", 2);
        var shot = Entry(clip.Shot, "Shot description", 2);
        void Change()
        {
            start.IsEnabled = visuals[source.SelectedIndex].Kind == CreatorAssetKind.Video;
            audioStart.IsEnabled = track.SelectedIndex >= 2;
        }
        source.SelectionChanged += (_, _) => Change();
        track.SelectionChanged += (_, _) => Change();
        Change();
        if (!await WindowActions.DialogAsync(Owner, index == p.Timeline.Length ? "Add shot" : "Edit shot",
            Stack(Field("Source", source), Columns(Field("Start (ms)", start), Field("Duration (ms)", duration)),
                Field("Audio", track), Field("Audio start (ms)", audioStart), Field("Shot", shot), Field("Caption", caption)),
            "Save shot")) return;
        static int Millis(TextBox field) => field.IsEnabled ? int.Parse(Value(field), CultureInfo.InvariantCulture) : 0;
        var edit = new CreatorClip(visuals[source.SelectedIndex].Id, Millis(duration), Millis(start), Optional(caption),
            Optional(shot), track.SelectedIndex == 1, track.SelectedIndex < 2 ? null : audio[track.SelectedIndex - 2].Id,
            Millis(audioStart));
        var clips = p.Timeline.ToList();
        if (index == clips.Count) clips.Add(edit);
        else clips[index] = edit;
        await SaveTimelineAsync(creator, p, clips);
    }

    private static Control CreatorPreview(CreatorProject p, CreatorContent content)
    {
        var panel = Stack(Text(content.Name, "section"), Text(content.Goal),
            Text("Selected assets", "label"), Text(content.SelectedAssetIds.Length == 0 ? "None" :
                string.Join(", ", content.SelectedAssetIds.Select(id => AssetName(p, id)))),
            Text("Script", "label"), Selectable(content.Script), Text("Timeline", "label"));
        foreach (var clip in content.Timeline)
            panel.Children.Add(Stack(Text(AssetName(p, clip.AssetId), "label"), Text(ShotDetail(p, clip))));
        return panel;
    }

    private void Proposals(CreatorService creator, CreatorProject p)
    {
        Add(Text("Proposed changes stay separate until you approve them. A newer edit can supersede an older proposal."));
        Add(ListItems(p.Proposals.Reverse().ToArray(), proposal =>
        {
            var actions = Row();
            if (proposal.Status == CreatorDecision.Pending)
            {
                actions.Children.Add(ActionButton("Review changes", async () =>
                {
                    var review = await creator.GetReviewAsync(p.Id, proposal.Id, Token);
                    if (!await WindowActions.DialogAsync(Owner, "Review changes", Stack(Text(proposal.Summary),
                        Text("Current version", "section"), Card(CreatorPreview(p, review.Before)),
                        Text("Proposed version", "section"), Card(CreatorPreview(p, review.After))), "Keep changes")) return;
                    await creator.ReviewAsync(p.Id, proposal.Id, true, Token);
                    await ReloadAsync("Changes accepted.");
                }, "primary"));
                actions.Children.Add(ActionButton("Reject", async () =>
                {
                    if (!await _shell.Actions.ConfirmAsync("Reject changes?", proposal.Summary, "Reject")) return;
                    await creator.ReviewAsync(p.Id, proposal.Id, false, Token);
                    await ReloadAsync("Changes rejected.");
                }, "danger"));
            }
            return Card(Text(proposal.Summary, "section"),
                Text($"{proposal.Status} · Based on v{proposal.BaseVersion} · {proposal.CreatedAt.LocalDateTime:g}"), actions);
        }, "Link a chat to ask your agent for an edit. Proposals will appear here."));
    }

    private void Versions(CreatorService creator, CreatorProject p)
    {
        Add(ListItems(p.History.Reverse().ToArray(), item =>
        {
            bool current = item.Version == p.Version;
            return Card(Pair(Stack(Text($"Version {item.Version} · {item.Summary}", "section"),
                Text(item.CreatedAt.LocalDateTime.ToString("g"))),
                ActionButton(current ? "View" : "Review and restore", async () =>
                {
                    var content = await creator.GetRevisionAsync(p.Id, item.Version, Token);
                    var accept = await WindowActions.DialogAsync(Owner, "Version " + item.Version, CreatorPreview(p, content),
                        current ? "Close" : "Restore as new version");
                    if (current || !accept) return;
                    await creator.RollbackAsync(p.Id, item.Version, Token);
                    await ReloadAsync("Earlier version restored.");
                })));
        }, "No saved versions."));
    }
}
