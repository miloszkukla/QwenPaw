using System.Collections;
using System.Globalization;
using System.Resources;
using Avalonia.Controls;

namespace QwenPaw.Desktop;

/// <summary>Desktop presentation only. Never change process culture, persisted identifiers or model inputs.</summary>
internal static class Loc
{
    internal const string SettingName = "desktop.language";
    private const string Extension = ".resources";
    private const string Prefix = "QwenPaw.Desktop.Localization.";

    internal sealed record Choice(string Code, string Name)
    {
        public override string ToString() => Name;
    }

    internal static IReadOnlyList<Choice> Languages { get; } =
    [
        new("en", "English"), new("ru", "Русский"), new("zh", "简体中文"), new("ja", "日本語"),
        new("pt-BR", "Português (Brasil)"), new("id", "Bahasa Indonesia"), new("vi", "Tiếng Việt")
    ];

    // The neutral resources determine the set of keys. A new localization catalog needs no registration.
    private static readonly Dictionary<string, ResourceManager> Catalogs = typeof(Loc).Assembly.GetManifestResourceNames()
        .Where(n => n.StartsWith(Prefix, StringComparison.Ordinal) && n.EndsWith(Extension, StringComparison.Ordinal))
        .ToDictionary(n => n[Prefix.Length..^Extension.Length], n => new ResourceManager(n[..^Extension.Length], typeof(Loc).Assembly),
            StringComparer.Ordinal);

    internal static string Language { get; private set; } = "en";
    private static IReadOnlyDictionary<string, string> _strings = Read("en");

    internal static string Normalize(string? requested)
    {
        var prefix = requested?.Trim().Split(['-', '_'], 2)[0];
        return Languages.FirstOrDefault(x => x.Code.Split('-')[0].Equals(prefix, StringComparison.OrdinalIgnoreCase))
            ?.Code ?? "en";
    }

    internal static string Get(string key) => _strings.GetValueOrDefault(key, key);

    internal static string PageTitle(string page)
    {
        string key = page switch
        {
            "Agents" => "Shell.Agents",
            "Goals and missions" => "Chat.GoalsAndMissions",
            _ => "Navigation." + page
        };
        return _strings.GetValueOrDefault(key, page);
    }

    internal static string Format(string key, params object?[] values) =>
        string.Format(CultureInfo.CurrentCulture, Get(key), values);

    internal static IReadOnlyDictionary<string, string> Read(string language)
    {
        var culture = language == "en" ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(language);
        var strings = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (group, manager) in Catalogs)
        {
            var english = manager.GetResourceSet(CultureInfo.InvariantCulture, true, false)!;
            foreach (DictionaryEntry item in english)
            {
                string key = (string)item.Key;
                string? value = manager.GetString(key, culture);
                strings.Add(group + "." + key, string.IsNullOrWhiteSpace(value) ? (string)item.Value! : value);
            }
        }
        return strings;
    }

    internal static ResourceDictionary Select(string? requested)
    {
        var language = Normalize(requested);
        var strings = language == Language ? _strings : Read(language);
        var dictionary = new ResourceDictionary();
        foreach (var (key, value) in strings) dictionary.Add("Loc." + key, value);
        Language = language;
        _strings = strings;
        return dictionary;
    }
}
