using QwenPaw.Media;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task EmbeddingsAsync(List<string> args)
    {
        var key = Option(args, "--key-env");
        var sendDimensions = Flag(args, "--send-dimensions");
        switch (args)
        {
            case [] or ["show"]:
                Json(host.Embeddings(Agent.Id));
                return;
            case ["check"]:
                var options = host.Embeddings(Agent.Id) ?? throw new InvalidOperationException("Set up embeddings first.");
                var result = await new EmbeddingClient(options).CheckAsync(token);
                Json(result);
                if (!result.Success) throw new InvalidOperationException(result.Message);
                return;
            case ["off"]:
                host.SaveEmbeddings(Agent.Id, null);
                return;
            case ["set", var backend, var url, var model, var size] when
                Enum.TryParse<EmbeddingBackend>(backend, true, out var kind) && int.TryParse(size, out var dimensions):
                host.SaveEmbeddings(Agent.Id, new(kind, url, model, dimensions, key, sendDimensions));
                Print("Enabled semantic search. Searches send queries and note passages to the configured endpoint.");
                return;
            default:
                throw new ArgumentException("Use embeddings show, check, off or set <backend> <url> <model> <dimensions>.");
        }
    }

    private async Task VoiceAsync(List<string> args)
    {
        var key = Option(args, "--key-env");
        var language = Option(args, "--language");
        var ffmpeg = Option(args, "--ffmpeg");
        switch (args)
        {
            case [] or ["show"]:
                Json(host.Voice(Agent.Id));
                return;
            case ["off"]:
                host.SaveVoice(Agent.Id, null);
                return;
            case ["remote", var url, var model] when ffmpeg == null:
                host.SaveVoice(Agent.Id, new(Remote: new(url, model, key, language)));
                return;
            case ["local", var executable, var file] when key == null:
                host.SaveVoice(Agent.Id, new(Local: new(Path.GetFullPath(executable), Path.GetFullPath(file),
                    language, ffmpeg == null ? null : Path.GetFullPath(ffmpeg))));
                return;
            case ["transcribe", var path]:
                var profile = host.Voice(Agent.Id) ?? throw new InvalidOperationException("Set up voice transcription first.");
                Print(await profile.CreateClient().TranscribeFileAsync(Path.GetFullPath(path), token));
                return;
            default:
                throw new ArgumentException("Use voice local, remote, show, off or transcribe <file>.");
        }
    }
}
