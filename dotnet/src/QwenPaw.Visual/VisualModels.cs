using QwenPaw.Core;

namespace QwenPaw.Visual;

public enum VisualEffort { Low, Medium, High }

public sealed record VisualCompactOptions(bool Enabled = false, VisualEffort Effort = VisualEffort.Low,
    int KeepRecentTurns = 2, int MaxImages = 64, bool MediaStripped = false,
    IReadOnlySet<string>? ContextMessageIds = null);

/// <summary>Text counts use the configured tokenizer. Image cost is an estimate based on actual rendered geometry.</summary>
public sealed record VisualCompactReceipt(bool Applied, string Reason, int SourceTokens = 0, int TextTokens = 0,
    int ImageTokens = 0, int ImageCount = 0, int MessageCount = 0, int TurnCount = 0, int Start = 0)
{
    public int ReplacementTokens => TextTokens + ImageTokens;
    public int SavedTokens => Applied ? Math.Max(0, SourceTokens - ReplacementTokens) : 0;
    public double SavingsRatio => SourceTokens == 0 ? 0 : (double)SavedTokens / SourceTokens;
}

public sealed record VisualCompactResult(IReadOnlyList<ChatMessage> Messages, VisualCompactReceipt Receipt,
    VisualRecall? Recall = null);

public sealed record VisualPage(int Width, int Height, byte[] Png, int EscapedCharacters)
{
    public int PatchCount => (Width + 27) / 28 * ((Height + 27) / 28);
}
