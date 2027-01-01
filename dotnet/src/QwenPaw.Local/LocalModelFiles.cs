using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

[assembly: InternalsVisibleTo("QwenPaw.Local.Tests")]

namespace QwenPaw.Local;

/// <summary>Pass explicit paths only for a trusted llama-server binary and a trusted local GGUF.</summary>
public sealed record LocalModelFiles(string ServerPath, string ModelPath)
{
    internal RuntimeRelease? Release { get; init; }
    internal bool VerifyFlash { get; init; }
    internal RegisteredModel? Registration { get; init; }
}

public sealed record LocalModelOptions(string Model = "QwenPaw-Flash-2B", int ContextSize = 8192,
    int MaxTokens = 1024, int Threads = 0, bool Thinking = false, int? ReasoningBudget = null);

public sealed record LocalProgress(string Stage, long Bytes, long TotalBytes)
{
    public double Fraction => TotalBytes > 0 ? Math.Clamp((double)Bytes / TotalBytes, 0, 1) : 0;
}

internal sealed record Artifact(string FileName, Uri Source, long Size, string Sha256);

internal sealed record RuntimeRelease(string Platform, string Archive, long Size, string Sha256, string InstalledHash,
    Artifact? DecisionModel = null)
{
    internal const string Version = "b13866";
    private const string ModelRevision = "18f17bf4a9f1be3897bc18758be512983206f89c";
    private const string ModelName = "QwenPaw-flash-2B-20260330-q4.gguf";

    internal static readonly Artifact Flash = new(ModelName,
        new($"https://huggingface.co/agentscope-ai/QwenPaw-Flash-2B-Q4_K_M/resolve/{ModelRevision}/{ModelName}"),
        1560460928, "fb733894f63e3b17bf539f1a1760e754d68138a18e432fb20bafbde800795ac0");

    internal bool IsPiccolo => DecisionModel is not null;
    internal string Tag => IsPiccolo ? PiccoloRelease.Version : Version;
    internal Artifact Model => DecisionModel ?? Flash;
    internal string Executable => Platform.StartsWith("win-", StringComparison.Ordinal) ? "llama-server.exe" : "llama-server";
    internal Artifact Bundle
    {
        get
        {
            var name = $"llama-{Tag}-bin-{Archive}";
            if (IsPiccolo)
                return new(name, new($"{PiccoloRelease.Source}/{Tag}/{name}"), Size, Sha256);
            return new(name, new($"https://github.com/ggml-org/llama.cpp/releases/download/{Version}/{name}"), Size, Sha256);
        }
    }

    // Archive hashes come from the GitHub release. The second hash pins the installed payload
    // including library aliases, so a warm start verifies the runtime without another download.
    internal static readonly RuntimeRelease[] Supported =
    [
        new("linux-x64", "ubuntu-x64.tar.gz", 24926563,
            "d08b17a5361a6588b59d56caddc4d4677d2cb86c7857328612577e095db7e243",
            "d9452a8172658ba3412911e5ec1a8dcace447b47de9994603e09aa3395c4cf7e"),
        new("linux-arm64", "ubuntu-arm64.tar.gz", 20362424,
            "a36a03a45353c92db906cf050c51ae81d1be896090db8d8d63c9096c8a566110",
            "fd58e026bbdf5925d5b3ee76a4200c2feac88a4862280f97632aa35fceeb6023"),
        new("osx-arm64", "macos-arm64.tar.gz", 17997750,
            "b6934f411c173c08ce5cb22e11a28b39244d634f21f6c655e1d47da88724575f",
            "00c4a2f58303c8ae08d7d09e609721987cb4cb96080ff08412bae5211953019f"),
        new("win-x64", "win-cpu-x64.zip", 27842445,
            "9fe68e75a869bed73bbd422e30f0aeede5653278928f08082b75d05e5e11556a",
            "4039a3547783472b4c96cb5576363326b8387c9e3b9b35d8893686d73d801a4b"),
        new("win-arm64", "win-cpu-arm64.zip", 15669086,
            "cdc2ba6ad2fd126191b74d3f6ae46b28ad55b57c300919ed81b75a7e42ec4c92",
            "80b7d20f5e491ae470d6fa6a88e08233b956ad0e58ed3226d09dab03fc8057da")
    ];

    internal static RuntimeRelease? Current => ForPlatform(Supported);

    internal static RuntimeRelease? ForPlatform(RuntimeRelease[] supported)
    {
        var os = OperatingSystem.IsLinux() ? "linux" : OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsWindows() ? "win" : "";
        var platform = os + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        return Array.Find(supported, release => release.Platform == platform);
    }
}
