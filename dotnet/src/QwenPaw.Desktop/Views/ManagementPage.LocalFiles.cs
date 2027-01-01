using Avalonia.Controls;
using Avalonia.Platform.Storage;
using QwenPaw.Host;
using QwenPaw.Local;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void LocalFiles()
    {
        var local = Host.Models;
        var library = local.Library;
        var list = library.List();
        var operation = Stack();
        Add(Pair(Text("Local model files", "title"), ActionButton("Add GGUF", () => AddGgufAsync(operation), "primary")),
            Text("Select a trusted single-file GGUF on this computer. QwenPaw checks the file and keeps a reference. " +
                "Only one chat model runs locally at a time."), operation);

        if (!local.Installer.IsSupported)
            Add(Text("This platform has no bundled llama.cpp runtime. Local file references cannot start here.", "error"));
        else if (!library.IsRuntimeInstalled && list.Count > 0)
        {
            var selection = Select(list.Select(item => item.Alias), list[0].Alias);
            Add(Card(Text("Local runtime required", "section"),
                Text($"Download {library.RuntimeDownloadSize / 1e6:0.#} MB from the llama.cpp release on GitHub. " +
                    "Your model stays on this computer."),
                Field("Verify this file before installing", selection),
                ActionButton("Install llama.cpp", () => ModelFileTaskAsync(operation, async (progress, token) =>
                {
                    var entry = list.Single(item => item.Alias == (string)selection.SelectedItem!);
                    if (library.Get(entry.Alias) != entry) throw new InvalidOperationException("Review the current file first.");
                    await library.InstallRuntimeAsync(entry.Alias, progress, token);
                    return "Local runtime installed.";
                }))));
        }

        Add(ListItems(list, entry =>
        {
            var provider = ModelRouter.GgufProfile(entry);
            var use = ActionButton("Use model", () =>
            {
                if (Host.Provider(provider.Id) != provider) throw new InvalidOperationException("Review the current reference first.");
                _shell.ChooseProviderCommand.Execute(provider);
                if (!_shell.Error) _shell.Navigate("Chat");
            });
            use.IsEnabled = local.IsReadyFor(provider) && _shell.Provider != provider;
            var verify = ActionButton("Verify file", () => ModelFileTaskAsync(operation, async (progress, token) =>
            {
                var current = await library.ValidateAsync(entry.Alias, progress, token);
                if (current != entry) throw new InvalidOperationException("The selected reference changed.");
                return $"Verified the contents of {entry.Alias}.";
            }), "flat");
            var forget = ActionButton("Forget", async () =>
            {
                if (!await _shell.Actions.ConfirmAsync("Forget local model?",
                    $"Remove the reference to {entry.Alias}? The original GGUF stays on disk.", "Forget")) return;
                await Host.ForgetGgufAsync(entry.Alias, entry.Revision, Token);
                await ReloadAsync("Removed the reference. The original model is unchanged.");
            }, "danger");
            return Card(Pair(Text(entry.Alias, "section"), Text($"GGUF v{entry.GgufVersion} · {entry.Size / 1e9:0.##} GB")),
                Selectable(entry.ModelPath, true), Text("SHA-256", "label"), Selectable(entry.Sha256, true),
                Row(use, verify, forget));
        }, "No local files registered. The bundled Flash model is available under Chat models."));
    }

    private async Task AddGgufAsync(StackPanel operation)
    {
        var files = await Owner.StorageProvider.OpenFilePickerAsync(new()
        {
            Title = "Choose a trusted GGUF",
            FileTypeFilter = [new FilePickerFileType("GGUF model") { Patterns = ["*.gguf"] }]
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is not { } path || Token.IsCancellationRequested) return;
        var alias = Entry(null, "my-model");
        var hash = Entry(null, "Publisher’s SHA-256, if available");
        var body = Stack(Selectable(path, true),
            Text("Choose a model from a source you trust. When you select it in chat, llama.cpp will load the file locally. " +
                "The original file must stay in this location."),
            Field("Short name", alias), Text("Use lowercase letters, digits and hyphens."),
            Field("Expected SHA-256 (optional)", hash));
        if (!await WindowActions.DialogAsync(Owner, "Register local model", body, "Check and add", token: Token)) return;
        string name = Value(alias);
        string? digest = Optional(hash);
        await ModelFileTaskAsync(operation, async (progress, token) =>
        {
            await Host.RegisterGgufAsync(name, path, digest, progress, token);
            return $"Registered {name}.";
        });
    }

    private async Task ModelFileTaskAsync(StackPanel panel, Func<IProgress<LocalProgress>, CancellationToken, Task<string>> action)
    {
        if (panel.Children.Count != 0) throw new InvalidOperationException("Finish or cancel the current check first.");
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var status = Text("Checking local files…");
        var bar = new ProgressBar { Minimum = 0, Maximum = 1 };
        panel.Children.Add(Pair(status, ActionButton("Cancel", source.Cancel)));
        panel.Children.Add(bar);
        void Stop(object? sender, Avalonia.VisualTreeAttachmentEventArgs e) => source.Cancel();
        panel.DetachedFromVisualTree += Stop;
        string message;
        try
        {
            message = await action(new Progress<LocalProgress>(value =>
            {
                bar.Value = value.Fraction;
                status.Text = $"{value.Stage} · {value.Fraction:P0}";
            }), source.Token);
            source.Token.ThrowIfCancellationRequested();
        }
        finally
        {
            panel.DetachedFromVisualTree -= Stop;
            panel.Children.Clear();
        }
        await ReloadAsync(message);
    }
}
