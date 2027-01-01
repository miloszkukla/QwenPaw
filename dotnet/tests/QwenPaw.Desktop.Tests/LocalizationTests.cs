using System.Collections;
using System.Globalization;
using System.Resources;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Desktop.Views;

namespace QwenPaw.Desktop.Tests;

public sealed class LocalizationTests
{
    [Theory]
    [InlineData(null, "en")]
    [InlineData("", "en")]
    [InlineData("unknown", "en")]
    [InlineData("en-GB", "en")]
    [InlineData("RU-ru", "ru")]
    [InlineData("zh-Hans-CN", "zh")]
    [InlineData("ja_JP", "ja")]
    [InlineData("pt", "pt-BR")]
    [InlineData("pt-br", "pt-BR")]
    [InlineData("pt-PT", "pt-BR")]
    [InlineData("id-ID", "id")]
    [InlineData("vi-VN", "vi")]
    public void LanguageCodesMatchTheConsole(string? input, string expected) =>
        Assert.Equal(expected, Loc.Normalize(input));

    [Fact]
    public void UnavailableSatelliteFallsBackToTheEntireEnglishCatalog()
    {
        var english = Loc.Read("en");
        Assert.Equal("Preferences", english["Settings.Preferences"]);
        Assert.Equal("New chat", english["Navigation.NewChat"]);
        Assert.Equal("Message your agent…", english["Chat.ComposerPlaceholder"]);
        Assert.Equal("Project files", english["Workspace.ProjectFiles"]);
        Assert.Equal(english.OrderBy(x => x.Key), Loc.Read("fr").OrderBy(x => x.Key));
    }

    [Fact]
    public void EverySatelliteHasMatchingKeysAndFormatArgumentsWithoutFallback()
    {
        Assert.Equal(["en", "ru", "zh", "ja", "pt-BR", "id", "vi"], Loc.Languages.Select(l => l.Code));
        var assembly = typeof(App).Assembly;
        foreach (var group in Loc.Read("en").Keys.Select(k => k.Split('.')[0]).Distinct())
        {
            var manager = new ResourceManager("QwenPaw.Desktop.Localization." + group, assembly);
            var english = Strings(CultureInfo.InvariantCulture);
            foreach (var language in Loc.Languages.Skip(1))
            {
                var translations = Strings(CultureInfo.GetCultureInfo(language.Code));
                Assert.Equal(english.Keys.Order(), translations.Keys.Order());
                foreach (var (key, value) in translations)
                {
                    Assert.False(string.IsNullOrWhiteSpace(value), $"{language.Code} {group}.{key}");
                    Assert.Equal(Arguments(english[key]), Arguments(value));
                    Assert.Equal(System.Text.CompositeFormat.Parse(english[key]).MinimumArgumentCount,
                        System.Text.CompositeFormat.Parse(value).MinimumArgumentCount);
                }
            }

            Dictionary<string, string> Strings(CultureInfo culture)
            {
                var set = manager.GetResourceSet(culture, createIfNotExists: true, tryParents: false);
                Assert.NotNull(set);
                return set.Cast<DictionaryEntry>().ToDictionary(e => (string)e.Key, e => (string)e.Value!);
            }
        }

        static string[] Arguments(string value) =>
            Regex.Matches(value, @"\{\d+(?::[^}]+)?\}").Select(m => m.Value).Order().ToArray();
    }
}

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task LanguageSelectionPersistsWithoutChangingRoutesThemeOrDraft()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        var theme = app.RequestedThemeVariant;
        var culture = CultureInfo.CurrentCulture;
        var uiCulture = CultureInfo.CurrentUICulture;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                Assert.Null(host.Store.Setting("desktop.language"));
                app.RestoreLanguage(host);
                Assert.Equal("en", Loc.Language);
                const string draft = "New chat {0} · 消息 — 100%";
                window.Model.Draft = draft;
                var input = Element<TextBox>(window, "ComposerInput");
                var send = Element<Button>(window, "Send");
                var action = send.Command;
                var settings = window.GetVisualDescendants().OfType<Button>().Single(b => b.Tag as string == "Settings");
                Assert.Equal("Settings", settings.CommandParameter);
                window.Model.Navigate("Settings");
                await UntilAsync(() => window.GetVisualDescendants().OfType<ComboBox>()
                    .Any(c => AutomationProperties.GetAutomationId(c) == "DesktopLanguage"));
                ComboBox Language() => Element<ComboBox>(window, "DesktopLanguage");
                Assert.Equal("English", Language().SelectedItem?.ToString());
                foreach (var language in Loc.Languages.Skip(1))
                {
                    Language().SelectedItem = language;
                    await UntilAsync(() => Loc.Language == language.Code &&
                        AutomationProperties.GetName(Language()) == Loc.Get("Settings.Language"));
                    Assert.Equal(language.Code, host.Store.Setting("desktop.language"));
                    Assert.Equal("Settings", window.Model.Page);
                    Assert.Equal(Loc.Get("Navigation.Settings"), window.Model.Header);
                    Assert.Equal("Settings", settings.CommandParameter);
                    Assert.Equal(language.Name, Language().SelectedItem?.ToString());
                    Assert.Equal(Loc.Get("Navigation.Settings"), Loc.PageTitle("Settings"));
                    Assert.Equal(Loc.Get("Shell.Agents"), Loc.PageTitle("Agents"));
                    Assert.Equal(Loc.Get("Chat.GoalsAndMissions"), Loc.PageTitle("Goals and missions"));
                    Assert.Equal("Future route", Loc.PageTitle("Future route"));
                    Assert.Contains(draft, Loc.Format("Shell.Greeting", draft));
                    Assert.Contains("48%", Loc.Format("Shell.ContextPercent", 48));
                    Assert.Equal(Loc.Get("Chat.ComposerPlaceholder"), input.PlaceholderText);
                    Assert.Equal(Loc.Get("Chat.Message"), AutomationProperties.GetName(input));
                    Assert.Equal(Loc.Get("Chat.SendTip"), ToolTip.GetTip(send));
                    Assert.Equal("Send", AutomationProperties.GetAutomationId(send));
                    Assert.Same(action, send.Command);
                    Assert.Equal(draft, window.Model.Draft);
                    Assert.Contains(settings.GetVisualDescendants().OfType<TextBlock>(),
                        t => t.Text == Loc.Get("Navigation.Settings"));
                    Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(),
                        b => b.Text == Loc.Get("Settings.Preferences") && b.IsEffectivelyVisible);
                    if (language.Code is "ru" or "zh" or "pt-BR")
                        await DrawAsync(window, "settings-" + language.Code);
                }
                Assert.Same(culture, CultureInfo.CurrentCulture);
                Assert.Same(uiCulture, CultureInfo.CurrentUICulture);
                var color = window.GetVisualDescendants().OfType<ComboBox>()
                    .Single(c => AutomationProperties.GetName(c) == Loc.Get("Settings.ColorTheme"));
                color.SelectedItem = "Dark";
                Assert.Equal("Dark", host.Store.Setting("theme"));
                Assert.Equal("vi", host.Store.Setting("desktop.language"));
                app.SetLanguage(null);
                Assert.Equal("en", Loc.Language);
                app.RestoreLanguage(host);
                Assert.Equal("vi", Loc.Language);
                window.Model.Navigate("Chat");
                await DrawAsync(window, "chat-vi");
                Assert.Equal(draft, input.Text);
                Assert.Equal("Chat", window.Model.Page);
                host.Store.SetSetting("desktop.language", "unrecognized");
                app.RestoreLanguage(host);
                Assert.Equal("Message your agent…", input.PlaceholderText);
                Assert.Equal("unrecognized", host.Store.Setting("desktop.language"));
            });
        }
        finally
        {
            app.SetLanguage(original);
            app.RequestedThemeVariant = theme;
        }
    }

    [AvaloniaFact]
    public async Task TranslatedContextAndMessagesPreserveTheOriginalConversation()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                const string title = "Archive chat";
                const string content = "New chat · {0} · Current tools";
                var chat = host.CreateChat("default", title, "codex");
                host.Store.Append(chat.Id, new(Core.Role.User, content));
                host.Store.Append(chat.Id, new(Core.Role.Assistant, "Sample message"));
                window.Model.SelectChat(chat);
                window.Model.ToggleContextCommand.Execute(null);
                string sql = window.Model.Context.Sql;
                foreach (var code in new[] { "ru", "zh", "ja", "pt-BR", "id", "vi", "en" })
                {
                    app.SetLanguage(code);
                    window.Model.Refresh();
                    await UntilAsync(() => window.Model.Context.HasEstimate);
                    Assert.Equal(Loc.Format("Shell.ContextPercent", window.Model.Context.Percent), window.Model.ContextLabel);
                    await DrawAsync(window, "context-" + code);
                    var buttons = window.GetVisualDescendants().OfType<Button>().ToArray();
                    Assert.Contains(buttons, b => b.Content?.ToString() == Loc.Get("Workspace.CompactConversation"));
                    Assert.Contains(buttons, b => AutomationProperties.GetName(b) == Loc.Get("Chat.CopyText"));
                    Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(),
                        t => t.PlaceholderText == Loc.Get("Workspace.RecallPlaceholder") &&
                            AutomationProperties.GetName(t) == Loc.Get("Workspace.RecallQuery"));
                    Assert.Equal(sql, window.Model.Context.Sql);
                    Assert.Equal(title, window.Model.Header);
                    Assert.Equal(content, window.Model.Messages[0].Raw.Text);
                    Assert.Equal(content, host.Store.History(chat.Id).First().Text);
                }
            });
        }
        finally { app.SetLanguage(original); }
    }

    [AvaloniaFact]
    public async Task ExistingSearchAndEditorWindowsFollowLiveResourceChanges()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        var search = new MessageSearch();
        var editor = new ProjectEditor();
        try
        {
            search.Show();
            editor.Show();
            var query = Element<TextBox>(search, "MessageQuery");
            var create = Element<Button>(editor, "NewProjectFile");
            foreach (string code in new[] { "ja", "id", "en" })
            {
                app.SetLanguage(code);
                await DrawAsync(editor, "editor-" + code);
                Assert.Equal(Loc.Get("Workspace.ProjectFiles"), editor.Title);
                Assert.Equal(Loc.Get("Workspace.NewFile"), AutomationProperties.GetName(create));
                Assert.Equal(Loc.Get("Workspace.NewFile"), ToolTip.GetTip(create));
                Assert.Equal(Loc.Get("Chat.FindMessages"), search.Title);
                Assert.Equal(Loc.Get("Chat.SearchMessageText"), query.PlaceholderText);
                Assert.Equal("MessageQuery", AutomationProperties.GetAutomationId(query));
            }
        }
        finally
        {
            search.Close();
            editor.Close();
            app.SetLanguage(original);
        }
    }
}
