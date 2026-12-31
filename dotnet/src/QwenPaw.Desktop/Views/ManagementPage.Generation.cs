using System.Globalization;
using System.Text.Json;
using Avalonia.Controls;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Providers;

namespace QwenPaw.Desktop.Views;

public sealed partial class ManagementPage
{
    private async Task EditGenerationAsync(ProviderProfile profile)
    {
        var supported = ProviderGeneration.Capabilities(profile);
        var culture = CultureInfo.InvariantCulture;
        var entries = new Dictionary<string, TextBox>();
        var body = Stack(Text(profile.Name + " · " + profile.Model, "section"),
            Text("Leave optional fields blank for the provider’s defaults. Settings apply to this provider across agents."));
        Control Number(string field, string label, IFormattable? value, string hint)
        {
            var box = Entry(value?.ToString(null, culture), hint);
            entries.Add(field, box);
            return Field(label, box);
        }
        body.Children.Add(Columns(Number("max_tokens", "Output tokens", profile.MaxTokens, "Required"),
            Number("temperature", "Temperature", profile.Temperature, profile.Kind == ProviderKind.Anthropic ? "0–1" : "0–2")));
        if (profile.Kind == ProviderKind.Anthropic)
            body.Children.Add(Text("For Anthropic choose either temperature or top P."));
        var probability = Number("top_p", "Top P", profile.TopP, "Above 0, up to 1");
        body.Children.Add(supported.TopK ? Columns(probability, Number("top_k", "Top K", profile.TopK, "1–100")) : probability);
        if (supported.FrequencyPenalty && supported.PresencePenalty)
            body.Children.Add(Columns(Number("frequency_penalty", "Frequency penalty", profile.FrequencyPenalty, "−2 to 2"),
                Number("presence_penalty", "Presence penalty", profile.PresencePenalty, "−2 to 2")));
        if (supported.Seed)
            body.Children.Add(Number("seed", "Seed", profile.Seed, "Nonnegative integer"));
        var stops = Entry(profile.Stop == null ? "" : JsonSerializer.Serialize(profile.Stop), """["END", "\n\n"]""");
        if (supported.Stop)
            body.Children.Add(Field($"Stop sequences (JSON array, up to {supported.MaxStopSequences})", stops));
        body.Children.Add(ActionButton("Clear optional settings", () =>
        {
            foreach (var (name, box) in entries)
                if (name != "max_tokens") box.Text = "";
            stops.Text = "";
        }, "flat"));
        ProviderProfile? updated = null;
        void Validate()
        {
            var values = new Dictionary<string, object?>();
            foreach (var (name, box) in entries)
            {
                if (Optional(box) is not { } text) values[name] = null;
                else if (name is "seed" or "max_tokens" or "top_k")
                    values[name] = int.Parse(text, NumberStyles.Integer, culture);
                else if (double.TryParse(text, NumberStyles.Float, culture, out var value) && double.IsFinite(value))
                    values[name] = value;
                else throw new ArgumentException("Enter a finite number using a decimal point.");
            }
            if (supported.Stop)
            {
                try { values["stop"] = Optional(stops) is { } json ? JsonSerializer.Deserialize<string[]>(json) : null; }
                catch (JsonException) { throw new ArgumentException("Enter stop sequences as a JSON list of strings."); }
            }
            updated = GenerationParameters.Apply(profile, JsonSerializer.Serialize(values));
        }
        if (!await WindowActions.DialogAsync(Owner, "Generation settings", body, "Save", validate: Validate)) return;
        var latest = Host.Provider(profile.Id);
        if (GenerationParameters.Describe(latest) != GenerationParameters.Describe(profile) ||
            latest with { Stop = null } != profile with { Stop = null })
            throw new InvalidOperationException("The provider changed. Reopen its settings.");
        Host.SaveProvider(updated!);
        await ReloadAsync("Generation settings saved.");
    }
}
