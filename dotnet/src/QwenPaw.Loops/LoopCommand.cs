using System.Globalization;
using System.Text;

namespace QwenPaw.Loops;

public enum LoopAction { Start, Status, List, Confirm, Run, Pause, Resume, Cancel, Help }

public sealed record LoopCommand(LoopMode Mode, LoopAction Action, string? Objective = null, string? LoopId = null,
    long? Revision = null, string? VerificationInstructions = null, int? MaxIterations = null, long? MaxTokens = null,
    int? MaxToolCalls = null, int? TimeoutSeconds = null, int? MaxRetriesPerStory = null)
{
    public LoopBudget Budget(LoopBudget? prior = null)
    {
        prior ??= new();
        return new(MaxIterations ?? prior.MaxIterations, MaxTokens ?? prior.MaxTokens, MaxToolCalls ?? prior.MaxToolCalls,
            TimeoutSeconds switch { null => prior.Timeout, 0 => null, int seconds => TimeSpan.FromSeconds(seconds) },
            MaxRetriesPerStory ?? prior.MaxRetriesPerStory);
    }

    /// <summary>Recognize chat commands. Return null for ordinary text and unrelated slash commands.</summary>
    public static LoopCommand? Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        text = text.Trim();
        if (!text.StartsWith('/')) return null;
        int split = 1;
        while (split < text.Length && !char.IsWhiteSpace(text[split])) split++;
        if (ModeFor(text[1..split]) is not { } mode) return null;
        if (text.Length > 40000) throw new FormatException("Loop command is too long.");
        return Read(mode, Words(text[split..]));
    }

    /// <summary>For a CLI use the original argument list, including goal or mission. Preserve shell quoting boundaries.</summary>
    public static LoopCommand? Parse(IReadOnlyList<string> args)
    {
        if (args.Count == 0 || ModeFor(args[0].TrimStart('/')) is not { } mode) return null;
        if (args.Sum(s => (long)s.Length + 1) > 40000) throw new FormatException("Loop command is too long.");
        return Read(mode, args.Skip(1).Select(a => new Word(a)).ToList());
    }

    private static LoopMode? ModeFor(string name) => name.ToLowerInvariant() switch
    {
        "goal" => LoopMode.Goal,
        "mission" => LoopMode.Mission,
        _ => null
    };

    private readonly record struct Word(string Value, bool Literal = false);

    private static List<Word> Words(string text)
    {
        List<Word> result = [];
        int i = 0;
        while (i < text.Length)
        {
            if (char.IsWhiteSpace(text[i])) { i++; continue; }
            int start = i;
            if (text[i] is not ('\'' or '"'))
            {
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                var word = text[start..i];
                result.Add(new(word));
                if (word != "--") continue;
                if (i < text.Length) result.Add(new(text[i..].Trim(), Literal: true));
                break;
            }

            var quote = text[i++];
            var value = new StringBuilder();
            while (i < text.Length && text[i] != quote)
            {
                if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] == quote) i++;
                value.Append(text[i++]);
            }
            if (i == text.Length) throw new FormatException("Unclosed quotation in loop command.");
            i++;
            if (i < text.Length && !char.IsWhiteSpace(text[i]))
                throw new FormatException("Separate quoted arguments with whitespace.");
            result.Add(new(value.ToString(), Literal: true));
        }
        return result;
    }

    private static LoopCommand Read(LoopMode mode, IReadOnlyList<Word> words)
    {
        if (words.Count == 0) return new(mode, LoopAction.Help);
        var action = words[0].Literal ? LoopAction.Start : words[0].Value switch
        {
            "status" => LoopAction.Status,
            "list" when words.Count == 1 => LoopAction.List,
            "confirm" => LoopAction.Confirm,
            "run" when words.Count == 1 || IsId(LoopMode.Goal, words[1].Value) ||
                IsId(LoopMode.Mission, words[1].Value) => LoopAction.Run,
            "pause" => LoopAction.Pause,
            "resume" => LoopAction.Resume,
            "cancel" => LoopAction.Cancel,
            "help" or "--help" when words.Count == 1 => LoopAction.Help,
            _ => LoopAction.Start
        };
        if (action == LoopAction.Confirm && mode != LoopMode.Mission)
            throw new FormatException("Only a mission plan needs confirmation.");
        var command = new LoopCommand(mode, action);
        var positional = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool literal = false;
        int index = action == LoopAction.Start ? 0 : 1;
        for (; index < words.Count; index++)
        {
            var word = words[index];
            if (literal || word.Literal || !word.Value.StartsWith("--", StringComparison.Ordinal))
            {
                positional.Add(word.Value);
                continue;
            }
            if (word.Value == "--") { literal = true; continue; }
            if (!seen.Add(word.Value)) throw new FormatException("Duplicate loop option.");
            if (++index >= words.Count || !words[index].Literal && words[index].Value.StartsWith("--", StringComparison.Ordinal))
                throw new FormatException("Missing loop option value.");
            command = command.WithOption(word.Value, words[index].Value);
        }

        if (action == LoopAction.Start)
        {
            var objective = string.Join(' ', positional).Trim();
            if (objective.Length is < 1 or > 32000) throw new FormatException("Provide an objective of 1 to 32,000 characters.");
            return command with { Objective = objective };
        }

        if (positional.Count > 1 || (positional.Count == 1 && !IsId(mode, positional[0])))
            throw new FormatException("Specify a single loop ID for this mode.");
        return command with { LoopId = positional.FirstOrDefault() };
    }

    private static bool IsId(LoopMode mode, string id)
    {
        string prefix = mode == LoopMode.Mission ? "mission-" : "goal-";
        return id.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(id[prefix.Length..], "N", out _);
    }

    private LoopCommand WithOption(string key, string value)
    {
        if (key == "--verify" && Mode == LoopMode.Mission && Action == LoopAction.Start)
        {
            if (string.IsNullOrWhiteSpace(value) || value.Length > 4000)
                throw new FormatException("Provide verification details of 1 to 4,000 characters.");
            return this with { VerificationInstructions = value };
        }
        if (key == "--revision" && Action == LoopAction.Confirm)
            return this with { Revision = Number(value, 1, long.MaxValue) };
        if (Action is not (LoopAction.Start or LoopAction.Resume)) throw new FormatException("Unexpected option for this action.");
        return key switch
        {
            "--max-iterations" => this with { MaxIterations = (int)Number(value, 1, Mode == LoopMode.Goal ? 500 : 100) },
            "--max-tokens" => this with { MaxTokens = Math.Max(0, Number(value, -1, long.MaxValue)) },
            "--max-tool-calls" => this with { MaxToolCalls = (int)Number(value, 0, int.MaxValue) },
            "--timeout-seconds" => this with { TimeoutSeconds = (int)Number(value, 0, 4294967) },
            "--max-retries" when Mode == LoopMode.Mission => this with { MaxRetriesPerStory = (int)Number(value, 0, 10) },
            _ => throw new FormatException("Unsupported loop option. Use -- before literal task text.")
        };
    }

    private static long Number(string value, long min, long max) =>
        long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long result) &&
        result >= min && result <= max ? result : throw new FormatException($"Expected an integer from {min} to {max}.");
}
