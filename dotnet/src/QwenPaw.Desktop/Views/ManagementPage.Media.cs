using Avalonia.Controls;
using QwenPaw.Browser;
using QwenPaw.Host;
using QwenPaw.Media;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private void Embeddings()
    {
        var current = Host.Embeddings(_agentId);
        var backend = Select(Enum.GetNames<EmbeddingBackend>(), (current?.Backend ?? EmbeddingBackend.Ollama).ToString());
        var url = Entry(current?.BaseUrl ?? "http://localhost:11434");
        var model = Entry(current?.Model ?? "nomic-embed-text");
        var dimensions = Entry((current?.Dimensions ?? 768).ToString());
        var key = Entry(current?.KeyVariable, "Optional variable name");
        var send = Toggle("Request this number of dimensions from the provider", current?.UseDimensions == true);
        var status = Text(current == null ? "Local keyword search is active." : $"Active · {current.Model} on {current.Backend}");
        EmbeddingOptions Options() => new(Enum.Parse<EmbeddingBackend>((string)backend.SelectedItem!), Value(url),
            Value(model), int.TryParse(Value(dimensions), out var n) && n is > 0 and <= 8192 ? n :
                throw new ArgumentException("Enter a vector size between 1 and 8192."), Optional(key), send.IsChecked == true,
            current?.MaxInputLength ?? 8192, current?.TimeoutSeconds ?? 30);

        var actions = Row(ActionButton("Save embeddings", async () =>
        {
            var options = Options();
            if (!await _shell.Actions.ConfirmAsync("Enable semantic memory search?",
                $"Send queries and passages from {Agent.Name}’s notes to {options.BaseUrl} on search?", "Enable")) return;
            Host.SaveEmbeddings(_agentId, options);
            await ReloadAsync("Semantic search enabled.");
        }, "primary"), ActionButton("Test connection", async () =>
        {
            var client = new EmbeddingClient(Options());
            status.Text = "Testing a short sample…";
            var result = await client.CheckAsync(Token);
            status.Text = result.Message + $" · {result.Duration.TotalSeconds:0.0}s";
        }));
        if (current != null) actions.Children.Add(ActionButton("Turn off", async () =>
        {
            Host.SaveEmbeddings(_agentId, null);
            await ReloadAsync("Using local keyword search.");
        }));
        Add(Text("Semantic memory search", "title"), Card(status,
            Text("Search related ideas in " + Agent.Name + "’s notes. The model receives your query and matching passages. " +
                "Use a local endpoint to keep them on this device."),
            Field("Provider", backend), Field("Base URL", url), Columns(Field("Model", model), Field("Dimensions", dimensions)),
            Field("API key environment variable", key), send, actions));
    }

    private Control PathField(string label, TextBox field) =>
        Field(label, Pair(field, ActionButton("Browse", async () =>
        {
            var selected = await PickPathAsync(label);
            if (selected != null) field.Text = selected;
        })));

    private void Voice()
    {
        var current = Host.Voice(_agentId);
        const string local = "Local Whisper";
        const string remote = "OpenAI-compatible endpoint";
        var backend = Select([local, remote], current?.Remote != null ? remote : local);
        var language = Entry(current?.Local?.Language ?? current?.Remote?.Language, "auto");
        var executable = Entry(current?.Local?.Executable, "whisper-cli");
        var file = Entry(current?.Local?.ModelPath, "ggml model file");
        var converter = Entry(current?.Local?.Ffmpeg, "Optional for 16 kHz mono PCM WAV");
        var url = Entry(current?.Remote?.BaseUrl, "https://api.openai.com/v1");
        var model = Entry(current?.Remote?.Model ?? "whisper-1");
        var key = Entry(current?.Remote?.KeyVariable, "Optional variable name");
        var localForm = Stack(Text("Choose trusted programs. Audio is processed on this computer."),
            PathField("Whisper executable", executable), PathField("Model file", file), PathField("FFmpeg executable", converter));
        var remoteForm = Stack(Text("The app asks for confirmation before uploading each recording."),
            Field("Base URL", url), Field("Transcription model", model), Field("API key environment variable", key));
        void Update()
        {
            localForm.IsVisible = (string)backend.SelectedItem! == local;
            remoteForm.IsVisible = !localForm.IsVisible;
        }
        backend.SelectionChanged += (_, _) => Update();
        Update();
        var actions = Row(ActionButton("Save voice settings", async () =>
        {
            VoiceProfile profile = localForm.IsVisible
                ? new(Local: new(Value(executable), Value(file), Optional(language), Optional(converter)))
                : new(Remote: new(Value(url), Value(model), Optional(key), Optional(language)));
            Host.SaveVoice(_agentId, profile);
            await ReloadAsync("Use the microphone to record a voice note or the audio button to open a recording.");
        }, "primary"));
        if (current != null) actions.Children.Add(ActionButton("Turn off", async () =>
        {
            Host.SaveVoice(_agentId, null);
            await ReloadAsync("Transcription disabled.");
        }));
        Add(Text("Voice transcription", "title"), Card(
            Text("Convert a recording into an editable chat draft for " + Agent.Name + ". Review it before sending."),
            Field("Transcription backend", backend), localForm, remoteForm,
            Field("Language code", language), Text("WAV, MP3, FLAC, OGG, WebM, M4A or AAC · up to 24 MB"), actions));
    }

    private void BrowserSettings()
    {
        if (Host.Browser.IsEnabled(_agentId))
        {
            var actions = Row(ActionButton("Disable and close all tabs", async () =>
            {
                await Host.Browser.DisableAsync(_agentId);
                await ReloadAsync("Browser access revoked for " + Agent.Name + ".");
            }, "danger"));
            if (_shell.Chat is { } chat && chat.AgentId == _agentId)
            {
                actions.Children.Add(ActionButton("Resume after handoff", () =>
                    _shell.Report(Host.Browser.Resume(_agentId, chat.Id) ? "Browser resumed." : "No pending handoff.", false)));
                actions.Children.Add(ActionButton("Close this chat’s browser", async () =>
                {
                    await Host.Browser.CloseAsync(_agentId, chat.Id);
                    _shell.Report("Closed this chat’s browser.", false);
                }));
            }
            Add(Card(Text("Browser access enabled", "section"),
                Text("Each conversation has its own temporary browser profile. Closing a browser discards its cookies and tabs."),
                actions));
            return;
        }

        var path = Entry(BrowserService.LocateExecutable(), "Choose Chrome, Chromium or Edge");
        var origins = Entry(null, "https://example.org", 3);
        var visible = Toggle("Show the browser window for manual steps", true);
        Add(Card(Text("Browser automation", "section"),
            Text("Allow the agent to read or interact with pages in a separate browser. Every tool call needs approval."),
            PathField("Trusted browser executable", path), Field("Allowed origins", origins),
            Text("Enter one origin per line, including https:// and any port. Include the sites needed for redirects and resources."),
            visible, ActionButton("Enable for this session", async () =>
            {
                var options = new BrowserOptions(Optional(path), visible.IsChecked != true, Values(origins));
                if (options.ExecutablePath == null) throw new ArgumentException("Select a browser executable.");
                if (options.AllowedOrigins!.Count == 0) throw new ArgumentException("Enter at least one allowed origin.");
                Host.Browser.Enable(_agentId, options);
                await ReloadAsync("Browser access enabled until you disable it or exit the app.");
            }, "primary")));
    }
}
