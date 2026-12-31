using QwenPaw.Core;

namespace QwenPaw.Host;

public sealed record SkillCommand(string Name, string Description, string Source, bool HasInput)
{
    public string Preview => $"/[{Name}] · {Description}\n{Source}\nUse /[{Name}] <task> to run this skill.";
}

public sealed partial class PawHost
{
    // An explicit bracketed name disambiguates skills that share a built-in command's name.
    public SkillCommand? ResolveSkill(ChatSpec chat, string input)
    {
        if (!input.StartsWith('/') || input.Length == 1 || input[1] == '/' ||
            chat is not { Channel: "console", Source: "chat", UserId: "local" }) return null;
        bool bracketed = input[1] == '[';
        string name;
        bool hasInput;
        if (bracketed)
        {
            int close = input.IndexOf(']', 2);
            if (close < 0) throw new ArgumentException("Close the skill name with ] or use // for a literal slash.");
            name = input[2..close].Trim();
            hasInput = !input.AsSpan(close + 1).Trim().IsEmpty;
        }
        else
        {
            var words = input[1..].Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || char.IsWhiteSpace(input[1])) return null;
            name = words[0];
            hasInput = words.Length > 1;
            if (name.ToLowerInvariant() is "goal" or "mission" or "advisor" or "help" or "proactive" or "clear" or
                "dump_history" or "load_history" or "auto_memory_status" or "new" or "status" or "daemon" or "model" or
                "skills" or "tools" or "approval" or "stop" or "checkpoint" or "context" or "compact" or "compact_str" or
                "history" or "message" or "usage") return null;
        }

        var workspace = Workspace(chat.AgentId);
        var matches = workspace.ListSkills().Where(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0)
        {
            if (!bracketed) return null;
            throw new ArgumentException("No matching skill in this workspace. Check /skills or use // for a literal slash.");
        }
        var skill = matches.Length == 1 ? matches[0] : matches.FirstOrDefault(s => s.Name == name)
            ?? throw new ArgumentException("Multiple skills have this name. Match the capitalization in /skills.");
        if (!skill.Enabled) throw new InvalidOperationException($"Review and enable {skill.Name} in Skills before using it.");
        var path = skill.BuiltIn ? $"Bundled · {skill.Name}/SKILL.md" :
            Path.Combine(workspace.Root, "skills", skill.Name, "SKILL.md");
        return new(skill.Name, skill.Description, path, hasInput);
    }
}
