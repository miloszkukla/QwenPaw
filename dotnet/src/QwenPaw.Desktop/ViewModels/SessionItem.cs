using CommunityToolkit.Mvvm.ComponentModel;
using QwenPaw.Storage;

namespace QwenPaw.Desktop.ViewModels;

public sealed partial class SessionItem(SessionSnapshot snapshot, Action selectionChanged) : ObservableObject
{
    internal SessionSnapshot Snapshot => snapshot;
    public string Title { get; } = Line(snapshot.Chat.Name);
    public string Details { get; } = Line($"{snapshot.Chat.Channel} · {snapshot.Chat.UserId}" +
        (snapshot.Chat.SessionId == snapshot.Chat.Id ? "" : $" · {snapshot.Chat.SessionId}"));
    public string Date => snapshot.Chat.UpdatedAt.ToLocalTime().ToString("g");
    public string Activity => Running ? Loc.Get("Sessions.Running") : Loc.Format("Sessions.Count", snapshot.MessageCount);
    public bool Archived => snapshot.Chat.Archived;
    public string ArchiveLabel => Loc.Get(Archived ? "Shell.Restore" : "Shell.Archive");
    public string SelectLabel => Loc.Format("Sessions.Select", Title);
    public bool Running => snapshot.Running;
    [ObservableProperty] public partial bool Selected { get; set; }
    partial void OnSelectedChanged(bool value) => selectionChanged();

    // Keep imported metadata on its own line in the deletion review.
    private static string Line(string value) => new(value.Select(c =>
        char.IsControl(c) || c is >= '\u2028' and <= '\u202E' or >= '\u2066' and <= '\u2069' ? ' ' : c).ToArray());
}
