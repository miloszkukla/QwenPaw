namespace QwenPaw.Local;

/// <summary>Installs the opt-in Piccolo decision runtime and its pinned Q4_K_M weights.</summary>
public sealed class PiccoloInstaller
{
    private readonly LocalModelInstaller _installer;

    public PiccoloInstaller(string root, HttpClient http)
        : this(root, http, PiccoloRelease.Current) { }

    internal PiccoloInstaller(string root, HttpClient http, RuntimeRelease? release)
    {
        if (release is { IsPiccolo: false })
            throw new ArgumentException("Choose the Piccolo runtime.", nameof(release));
        _installer = new(root, http, release);
    }

    public bool IsSupported => _installer.IsSupported;
    public string? Platform => _installer.Platform;
    public bool IsInstalled => _installer.IsInstalled;
    public long DownloadSize => _installer.DownloadSize;
    public LocalModelFiles Location => _installer.Location;

    public Task<LocalModelFiles> InstallAsync(IProgress<LocalProgress>? progress = null,
        CancellationToken cancellationToken = default) => _installer.InstallAsync(progress, cancellationToken);

    /// <summary>Verify an existing pinned model in place and install only the runtime.</summary>
    public Task<LocalModelFiles> InstallRuntimeAsync(string modelPath, IProgress<LocalProgress>? progress = null,
        CancellationToken cancellationToken = default) => _installer.InstallRuntimeAsync(modelPath, progress, cancellationToken);
}

internal static class PiccoloRelease
{
    internal const string Version = "piccolo-v1";
    internal const string Source = "https://download.qwenpaw.agentscope.io/files/models/llama_cpp";
    private const string Revision = "f59bb3818035bf8d5ec812c7a7022d9b03985f12";
    private const string FileName = "Piccolo-4B-Q4_K_M.gguf";

    internal static readonly Artifact Model = new(FileName,
        new($"https://huggingface.co/{PiccoloServer.Model}/resolve/{Revision}/{FileName}"),
        2708805184, "e49d15041cf7d23b4ec269600afca36d92447e62a9c2f4465bed4cecefcaca2a");

    // Pin each public CPU or Metal package and its complete extracted payload independently.
    internal static readonly RuntimeRelease[] Supported =
    [
        new("linux-x64", "ubuntu-x64.tar.gz", 27481089,
            "2afe70a6b0ec848db3d5a1f54f6d905e00fd796a01a8ec1e75108e4823d3a474",
            "47f1d842c4a57555d1f4ae35aea66e4f6217382c71c93096cb6f11978401c88d", Model),
        new("linux-arm64", "ubuntu-arm64.tar.gz", 20042071,
            "3f62e289acc67fc6264f778c28ca557d05ac1fbb3d115a456ab7c9c47557e535",
            "1bcb40b32d3b09470b7b23341dc3d0a76cca5ca72cfbe6bd1d04f74c7e9dd5b6", Model),
        new("osx-arm64", "macos-arm64.tar.gz", 17909806,
            "5781dbacda99562ebade227219623dc93ecc5af7435aea5979b8d6c5890836ef",
            "538af0d4a3ee1833d48431f1e9b402720d27f9bb4cd787818684172e8ba0f8d7", Model),
        new("osx-x64", "macos-x64.tar.gz", 26755309,
            "b36d27a0c052bf7c6444a35329e1994a9b9fe2ab1b32a30c1fb7db2ff28cf0ee",
            "11dcabc966f33de03cd8582687ee3eb9e7a4f5f93ef31453eed6d93223bb2ed6", Model),
        new("win-x64", "win-cpu-x64.zip", 13082557,
            "f68e59d5744a12b3c424b62eace590454c54833f35378cfec6f185dcaeed2c24",
            "aa2d8dda6eb944579acde6165bf309c098208e482650f4beab5d3c11d3ded37b", Model),
        new("win-arm64", "win-cpu-arm64.zip", 10851273,
            "85e88b20b00bf29af1e1848b7966c4ece02d4055b84bbd60d01301396da44084",
            "c75e89683e4e99126a4d74b24c4ce07090f438e9d7d431d4229ab500e8587fda", Model)
    ];

    internal static RuntimeRelease? Current => RuntimeRelease.ForPlatform(Supported);
}
