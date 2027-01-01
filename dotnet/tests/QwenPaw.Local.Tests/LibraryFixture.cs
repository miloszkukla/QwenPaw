using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace QwenPaw.Local.Tests;

internal sealed class LibraryFixture : IDisposable
{
    internal const string Alias = "model-1";
    internal readonly DirectoryInfo Directory = System.IO.Directory.CreateTempSubdirectory("paw-library-");
    internal readonly HttpClient Http;
    internal readonly LocalModelInstaller Installer;
    internal readonly LocalModelLibrary Library;
    internal readonly RuntimeRelease Release;
    internal readonly byte[] Archive;
    internal readonly List<Uri> Requests = [];
    internal string Root => Path.Combine(Directory.FullName, "models");
    internal string Registry => Path.Combine(Root, "gguf-library.json");
    internal string LockFile => Path.Combine(Root, ".gguf-library.lock");
    internal string Source => Path.Combine(Directory.FullName, "sample GGUF 甲.gguf");
    internal string Marker => Path.Combine(Root, "fixture.marker");
    internal string Server => Installer.Location.ServerPath;

    internal LibraryFixture()
    {
        File.WriteAllBytes(Source, Build());
        string exe = OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";
        string platform = OperatingSystem.IsWindows() ? "win-x64" : "linux-x64";
        byte[] stub = "#!/bin/sh\nprintf '%s\\n' \"$@\" > ../fixture.marker\nexit 1\n"u8.ToArray();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var stream = zip.CreateEntry(exe).Open();
            stream.Write(stub);
        }
        Archive = buffer.ToArray();
        string installed = Digest(Encoding.UTF8.GetBytes($"{exe}\t{Digest(stub)}\n"));
        Release = new(platform, "fixture.zip", Archive.Length, Digest(Archive), installed);
        Http = new HttpClient(new Handler(this));
        Installer = new LocalModelInstaller(Root, Http, Release);
        Library = new LocalModelLibrary(Installer);
    }

    private sealed class Handler(LibraryFixture fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            fixture.Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage { Content = new ByteArrayContent(fixture.Archive) });
        }
    }

    internal sealed class Progress(Action<LocalProgress> callback) : IProgress<LocalProgress>
    {
        public void Report(LocalProgress value) => callback(value);
    }

    internal async Task<LocalModelFiles> Install()
    {
        await Library.RegisterAsync(Alias, Source);
        var files = await Library.InstallRuntimeAsync(Alias);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(Server, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        return files;
    }

    internal static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static void String(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((long)bytes.Length);
        writer.Write(bytes);
    }

    internal static void Tensor(BinaryWriter writer, string name, int type = 0, long offset = 0, params long[] dimensions)
    {
        String(writer, name);
        writer.Write(dimensions.Length);
        foreach (long value in dimensions) writer.Write(value);
        writer.Write(type);
        writer.Write(offset);
    }

    internal static byte[] Build(int version = 3, int entries = 1, int tensors = 1,
        Action<BinaryWriter>? metadata = null, Action<BinaryWriter>? layout = null, int payload = 32, int alignment = 32)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true);
        writer.Write("GGUF"u8);
        writer.Write(version);
        writer.Write((long)tensors);
        writer.Write((long)entries);
        String(writer, "general.architecture");
        writer.Write(8);
        String(writer, "llama");
        metadata?.Invoke(writer);
        if (layout == null) Tensor(writer, "a.weight", 0, 0, 2, 4);
        else layout(writer);
        while (buffer.Length % alignment != 0) writer.Write((byte)0);
        writer.Write(new byte[payload]);
        return buffer.ToArray();
    }

    public void Dispose()
    {
        Http.Dispose();
        Directory.Delete(true);
    }
}