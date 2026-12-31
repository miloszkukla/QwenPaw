using Avalonia.Controls;
using Avalonia.Platform.Storage;
using QwenPaw.Pet;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private Border PetSettings()
    {
        var main = (MainWindow)Owner;
        var motion = Toggle("Reduce motion", Host.Store.Setting("pet-motion") == "reduced");
        var labels = Toggle("Show status labels", Host.Store.Setting("pet-labels") != "off");
        void Preferences()
        {
            Host.Store.SetSetting("pet-motion", motion.IsChecked == true ? "reduced" : null);
            Host.Store.SetSetting("pet-labels", labels.IsChecked == false ? "off" : null);
            main.Companion?.Preferences(motion.IsChecked == true, labels.IsChecked == true);
        }
        motion.IsCheckedChanged += (_, _) => _shell.Guard(Preferences);
        labels.IsCheckedChanged += (_, _) => _shell.Guard(Preferences);
        void Show(PetPackage package)
        {
            if (Token.IsCancellationRequested) return;
            main.ShowPet(package, motion.IsChecked == true, labels.IsChecked == true);
        }
        var show = ActionButton("Show Snowpaw", async () =>
        {
            var package = await Task.Run(PetPackage.LoadSnowpaw, Token);
            Show(package);
        }, "primary");
        var hide = ActionButton("Hide pet", () => main.Companion?.Close());
        var folder = ActionButton("Open folder", async () =>
        {
            var path = await FolderAsync("Choose a local pet folder");
            if (path != null) Show(await PetPackage.LoadAsync(path, Token));
        });
        var archive = ActionButton("Open ZIP", async () =>
        {
            var files = await main.StorageProvider.OpenFilePickerAsync(new()
            {
                Title = "Choose a pet package",
                FileTypeFilter = [new FilePickerFileType("Pet package") { Patterns = ["*.zip"] }]
            });
            using var file = files.FirstOrDefault();
            if (file == null) return;
            var path = file.TryGetLocalPath() ?? throw new InvalidOperationException("Choose a local ZIP archive.");
            Show(await PetPackage.LoadAsync(path, Token));
        });
        var card = Card(Text("Desktop pet", "section"),
            Text("Show a floating companion for the selected local chat. It stays above other windows and displays " +
                "activity and approval reminders without conversation text. Drag the pet to move it. Escape hides it."),
            Row(motion, labels), Row(show, folder, archive, hide));
        void State() => hide.IsVisible = main.Companion != null;
        card.AttachedToVisualTree += (_, _) => { main.CompanionChanged += State; State(); };
        card.DetachedFromVisualTree += (_, _) => main.CompanionChanged -= State;
        return card;
    }
}
