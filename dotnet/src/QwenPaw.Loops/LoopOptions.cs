using System.Text.Json;
using QwenPaw.Core;

namespace QwenPaw.Loops;

public sealed record LoopOptions(bool Repetition = true, bool CompletionCheck = false, int Reminders = 1,
    string Prompt = "Check your answer against the request. Complete any missing work.", bool CreateGoal = false,
    bool ToolBatches = false)
{
    public static LoopOptions Load(IPawStore store, string agentId)
    {
        if (store.Setting("loop-options:" + agentId) is not { } json) return new();
        var value = JsonSerializer.Deserialize<LoopOptions>(json) ?? throw new InvalidDataException("Invalid loop settings.");
        value.Validate();
        return value;
    }

    public void Save(IPawStore store, string agentId)
    {
        if (!store.Agents().Any(a => a.Id == agentId)) throw new KeyNotFoundException("Unknown agent.");
        Validate();
        store.SetSetting("loop-options:" + agentId, JsonSerializer.Serialize(this));
    }

    private void Validate()
    {
        if (Reminders is < 1 or > 10) throw new ArgumentOutOfRangeException(nameof(Reminders), "Use 1 to 10 reminders.");
        if (string.IsNullOrWhiteSpace(Prompt) || Prompt.Length > 4096)
            throw new ArgumentException("Enter a completion prompt up to 4096 characters long.");
    }
}
