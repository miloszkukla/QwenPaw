using System.Text.Json;
using QwenPaw.Core;
using QwenPaw.Runtime;
using QwenPaw.Workspace;

namespace QwenPaw.MediaTools.Tests;

public abstract class MediaFixture : IDisposable
{
    protected const string Image = "view_image", Audio = "view_audio", Video = "view_video",
        Send = "send_file_to_user";
    protected static CancellationToken Ct => TestContext.Current.CancellationToken;
    protected readonly DirectoryInfo Root = Directory.CreateTempSubdirectory("paw-media-tools-");
    protected readonly ChatSpec Chat = ChatSpec.Create("fixture-agent", "Offline", "fixture-session", "fixture-user");
    protected readonly List<(ChatSpec Chat, Attachment File)> Delivered = [];
    protected readonly WorkspaceService Files;

    protected MediaFixture() => Files = new(Root.FullName);

    protected Task Deliver(ChatSpec chat, Attachment file, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Delivered.Add((chat, file));
        return Task.CompletedTask;
    }

    protected async Task<ToolBinding> Tool(string name, MediaToolService? service = null) =>
        (await (service ?? new MediaToolService(Files, Deliver)).BindToolsAsync(Chat, Ct))
            .Single(t => t.Definition.Name == name);

    protected static ToolCall Call(string tool, string path)
    {
        string parameter = tool switch
        {
            Image => "image_path", Audio => "audio_path", Video => "video_path", _ => "file_path"
        };
        return new("fixture-call", tool, JsonSerializer.Serialize(new Dictionary<string, string>
            { [parameter] = path }));
    }

    protected async Task<ChatMessage> Invoke(string tool, string path, MediaToolService? service = null) =>
        await (await Tool(tool, service)).Execute(Call(tool, path), Ct);

    protected async Task Save(string name, byte[] bytes)
    {
        string path = Path.Combine(Root.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, Ct);
    }

    protected static byte[] Fixture(string extension)
    {
        // A single zero-valued PCM sample in a RIFF header. Other fixtures come from this repository.
        if (extension == "wav")
            return Convert.FromHexString("524946462600000057415645666D74201000000001000100803E0000007D00000200100064617461020000000000");
        using var resource = typeof(MediaFixture).Assembly.GetManifestResourceStream("fixture." + extension)!;
        using var copy = new MemoryStream();
        resource.CopyTo(copy);
        return copy.ToArray();
    }

    public void Dispose()
    {
        Root.Delete(true);
        GC.SuppressFinalize(this);
    }
}
