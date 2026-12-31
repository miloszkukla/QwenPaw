using System.Globalization;
using System.Text;

namespace QwenPaw.Modes;

public sealed record ModeCommand(WorkflowMode Mode, string Action, string? Objective, ModeOptions Options)
{
    private const int MaxCommandLength = 40000;
    private readonly record struct Word(string Value, bool Literal = false);

    /// <summary>Return null for ordinary text or an unrelated slash command.</summary>
    public static ModeCommand? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (!text.StartsWith('/')) return null;
        int split = 1;
        while (split < text.Length && !char.IsWhiteSpace(text[split])) split++;
        if (Recognize(text[1..split]) is not { } mode) return null;
        if (text.Length > MaxCommandLength) throw new FormatException("Workflow command is too long.");
        return Read(mode, Words(text[split..]));
    }

    /// <summary>Read already separated arguments without unquoting them a second time.</summary>
    public static ModeCommand? Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (args.Count == 0 || string.IsNullOrWhiteSpace(args[0])) return null;
        string first = args[0];
        if (Recognize(first.StartsWith('/') ? first[1..] : first) is not { } mode) return null;
        if (args.Count > MaxCommandLength || args.Any(value => value == null) ||
            args.Sum(value => (long)value.Length + 1) - 1 > MaxCommandLength)
            throw new FormatException("Invalid or oversized workflow arguments.");
        return Read(mode, args.Skip(1).Select(value => new Word(value)).ToArray());
    }

    private static WorkflowMode? Recognize(string name) => name.ToLowerInvariant() switch
    {
        "autopilot" => WorkflowMode.Autopilot,
        "ralph" => WorkflowMode.Ralph,
        "ultraqa" => WorkflowMode.UltraQA,
        "ultrawork" => WorkflowMode.Ultrawork,
        "team" => WorkflowMode.Team,
        _ => null
    };

    private static List<Word> Words(string text)
    {
        List<Word> words = [];
        int index = 0;
        while (index < text.Length)
        {
            if (char.IsWhiteSpace(text[index])) { index++; continue; }
            bool literal = text[index] is '\'' or '"' or '\\';
            var value = new StringBuilder();
            char quote = '\0';
            while (index < text.Length && (quote != '\0' || !char.IsWhiteSpace(text[index])))
            {
                char c = text[index++];
                if (quote == '\0' && c is '\'' or '"')
                    quote = c;
                else if (quote != '\0' && c == quote)
                    quote = '\0';
                else if (c == '\\' && quote != '\'')
                {
                    if (index >= text.Length) throw new FormatException("Incomplete escape in workflow command.");
                    char next = text[index];
                    if (next == '\\' || next == '"' || (quote == '\0' && (next == '\'' || char.IsWhiteSpace(next))))
                        value.Append(text[index++]);
                    else
                        value.Append(c);
                }
                else
                    value.Append(c);
            }
            if (quote != '\0') throw new FormatException("Unclosed quotation in workflow command.");
            var word = new Word(value.ToString(), literal);
            words.Add(word);
            if (word is { Value: "--", Literal: false })
            {
                // A free-form task may contain unbalanced quotes, flags or another command.
                if (index < text.Length) words.Add(new(text[index..].Trim(), Literal: true));
                break;
            }
        }
        return words;
    }

    private static ModeCommand Read(WorkflowMode mode, IReadOnlyList<Word> words)
    {
        if (words.Count == 0) return new(mode, "help", null, new());
        string? action = words[0].Literal ? null : words[0].Value.ToLowerInvariant();
        if (action is "help" or "--help" or "status" or "pause" or "resume" or "cancel" or "reset")
        {
            if (words.Count != 1) throw new FormatException("Workflow control actions take no arguments.");
            return new(mode, action == "--help" ? "help" : action, null, new());
        }

        int index = action == "start" ? 1 : 0;
        var options = new ModeOptions();
        if (mode == WorkflowMode.Team && index < words.Count && !words[index].Literal &&
            TryTeam(words[index].Value, out int count, out string role))
        {
            options = options with { AgentCount = count, AgentRole = role };
            index++;
        }

        bool literal = false;
        List<string> task = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        for (; index < words.Count; index++)
        {
            var word = words[index];
            if (literal || word.Literal || !word.Value.StartsWith("--", StringComparison.Ordinal))
            {
                task.Add(word.Value);
                continue;
            }
            if (word.Value == "--") { literal = true; continue; }

            int equals = word.Value.IndexOf('=');
            string flag = equals < 0 ? word.Value : word.Value[..equals];
            string? value = null;
            if (flag is "--critic" or "--custom")
            {
                if (equals >= 0)
                    value = word.Value[(equals + 1)..];
                else if (++index < words.Count && (words[index].Literal ||
                    !words[index].Value.StartsWith("--", StringComparison.Ordinal)))
                    value = words[index].Value;
                if (string.IsNullOrWhiteSpace(value)) throw new FormatException("Missing workflow option value.");
            }
            else if (equals >= 0)
                throw new FormatException("This workflow flag does not accept a value.");

            string category = flag is "--tests" or "--build" or "--lint" or "--typecheck" or "--custom" ? "qa" : flag;
            if (!seen.Add(category)) throw new FormatException("Duplicate or incompatible workflow options.");
            options = (mode, flag) switch
            {
                (WorkflowMode.Autopilot, "--skip-qa") => options with { SkipQa = true },
                (WorkflowMode.Autopilot, "--skip-validation") => options with { SkipValidation = true },
                (WorkflowMode.Ralph, "--no-deslop") => options with { NoDeslop = true },
                (WorkflowMode.Ralph, "--critic") => options with { Critic = ModeGuidance.ResolveRole(value!) },
                (WorkflowMode.UltraQA, "--interactive") => options with { Interactive = true },
                (WorkflowMode.UltraQA, "--tests" or "--build" or "--lint" or "--typecheck") =>
                    options with { QaGoal = flag[2..] },
                (WorkflowMode.UltraQA, "--custom") => options with { QaGoal = "custom", CustomCommand = value },
                _ => throw new FormatException("Unknown workflow option. Use -- before literal task text.")
            };
        }

        string objective = mode == WorkflowMode.UltraQA && task.Count == 0
            ? "Verify the selected QA goal."
            : string.Join(' ', task).Trim();
        try { ModeGuidance.Validate(mode, objective, options); }
        catch (ArgumentException error) { throw new FormatException(error.Message, error); }
        return new(mode, "start", objective, options);
    }

    private static bool TryTeam(string value, out int count, out string role)
    {
        count = 3;
        role = "executor";
        if (value is "executor" or "ralph") return true;
        int colon = value.IndexOf(':');
        if (colon < 0 || (colon > 0 && !char.IsAsciiDigit(value[0]) && value[0] is not ('+' or '-')))
            return false;
        if (!int.TryParse(value.AsSpan(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out count))
            throw new FormatException("Use N:role for a team assignment.");
        role = ModeGuidance.ResolveRole(value[(colon + 1)..]);
        return true;
    }
}
