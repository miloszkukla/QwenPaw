using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("QwenPaw.Media.Tests")]

namespace QwenPaw.Media;

public enum EmbeddingBackend { OpenAI, DashScope, DashScopeMultimodal, Gemini, Ollama }

public sealed record EmbeddingOptions(EmbeddingBackend Backend, string BaseUrl, string Model, int Dimensions,
    string? KeyVariable = null, bool UseDimensions = false, int MaxInputLength = 8192, int TimeoutSeconds = 30);

public sealed record EmbeddingCheck(bool Success, int ConfiguredDimensions, int? ActualDimensions,
    TimeSpan Duration, string Message);

public sealed record TranscriptionOptions(string BaseUrl, string Model,
    string? KeyVariable = null, string? Language = null, int TimeoutSeconds = 60);

public sealed record WhisperOptions(string Executable, string ModelPath,
    string? Language = null, string? Ffmpeg = null, int TimeoutSeconds = 300);

/// <summary>Safe to show in a host status message. Provider bodies and native diagnostics are excluded.</summary>
public class MediaException(string message) : Exception(message);
