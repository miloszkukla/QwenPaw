namespace QwenPaw.Tui;

internal enum Tone { Body, Accent, Panel, Label, Subtle, Highlight, Error, Success }

internal sealed record TerminalTheme(string Id, string Name, int Background, int Panel, int Highlight, int Accent)
{
    internal static readonly TerminalTheme[] Gallery =
    [
        new("original", "Original", 0x1d1308, 0x2c1d0e, 0x5a3614, 0xff7f16),
        new("funky", "Funky Paw Rave", 0x23153d, 0x351f57, 0x53218a, 0xff7ad9),
        new("cyberpunk", "Cyberpunk Alley", 0x071b2c, 0x101f3c, 0x163857, 0x00f5ff),
        new("greek", "Oracle Marble", 0x1f2330, 0x2b3140, 0x3d4660, 0xf4d58d),
        new("zen", "Zen Matcha", 0x14251d, 0x1c3428, 0x274a37, 0xa9f0b6),
        new("medieval", "Medieval Quest", 0x281b19, 0x38261f, 0x563722, 0xffb86b),
        new("jurassic", "Jurassic Ferns", 0x10261f, 0x17382c, 0x1d523d, 0x7cff6b),
        new("space", "Space Alien", 0x081525, 0x121a39, 0x1f295a, 0x9d8cff),
        new("mars", "Mars Invader", 0x251111, 0x3a1818, 0x5c241e, 0xff6d4d),
        new("ocean", "Deep Sea Synth", 0x071e24, 0x0d2e36, 0x134751, 0x55e6c1)
    ];

    internal static TerminalTheme Resolve(string value)
    {
        var prompt = value.Trim();
        var match = Gallery.FirstOrDefault(t => t.Id.Equals(prompt, StringComparison.OrdinalIgnoreCase) ||
            t.Name.Equals(prompt, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;
        var index = 0;
        foreach (var rune in prompt.EnumerateRunes()) index = (index + rune.Value) % Gallery.Length;
        return Gallery[index];
    }

    internal string Style(Tone tone, bool color)
    {
        if (!color) return tone is Tone.Label or Tone.Highlight ? "\x1b[0;7m" : "\x1b[0m";
        var foreground = tone switch
        {
            Tone.Accent or Tone.Label => Accent,
            Tone.Subtle => 0xb9b6bd,
            Tone.Error => 0xff887e,
            Tone.Success => 0x90dfb9,
            _ => 0xf6f5f5
        };
        var background = tone switch
        {
            Tone.Highlight => Highlight,
            Tone.Label or Tone.Panel => Panel,
            _ => Background
        };
        var bold = tone is Tone.Label or Tone.Accent or Tone.Highlight or Tone.Error ? "1;" : "";
        static string Rgb(int rgb) => $"{rgb >> 16};{(rgb >> 8) & 255};{rgb & 255}";
        return $"\x1b[0;{bold}38;2;{Rgb(foreground)};48;2;{Rgb(background)}m";
    }
}
