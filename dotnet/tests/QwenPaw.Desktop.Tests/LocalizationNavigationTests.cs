using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Desktop.Views;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    // Finish in English to exercise replacement of a translated catalog by the neutral one.
    private static IEnumerable<string> NavigationLanguages =>
        Loc.Languages.Skip(1).Select(language => language.Code).Append("en");

    [AvaloniaFact]
    public async Task ExistingGreetingAndEmptyHistoryFollowLanguageChanges()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, _) =>
            {
                var model = window.Model;
                var agent = model.Agent;
                var sidebar = window.GetVisualDescendants().OfType<Sidebar>().Single();
                var heading = sidebar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == model.HistoryHeading);
                var empty = sidebar.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == model.EmptyHistory);
                var greeting = window.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == model.Greeting);
                var create = Element<Button>(window, "NewChat");
                foreach (string code in NavigationLanguages)
                {
                    app.SetLanguage(code);
                    model.Refresh();
                    await UntilAsync(() => AutomationProperties.GetName(create) == Loc.Get("Navigation.NewChat"));
                    Assert.Null(model.Chat);
                    Assert.Equal(Loc.Get("Navigation.NewChat"), model.Header);
                    Assert.Same(model.NewChatCommand, create.Command);
                    Assert.Equal(agent.Id, model.Agent.Id);
                    Assert.Equal(Loc.Format("Shell.Greeting", agent.Name), greeting.Text);
                    Assert.Equal(Loc.Get("Shell.Context"), model.ContextLabel);
                    Assert.Equal(Loc.Get("Shell.Recent"), heading.Text);
                    Assert.Equal(Loc.Get("Shell.EmptyHistory"), empty.Text);
                    model.ToggleArchivedCommand.Execute(null);
                    Assert.Equal(Loc.Get("Shell.Archived"), heading.Text);
                    Assert.Equal(Loc.Get("Shell.EmptyArchive"), empty.Text);
                    model.ToggleArchivedCommand.Execute(null);
                }

                model.Search = "no matching conversation";
                foreach (string code in NavigationLanguages)
                {
                    app.SetLanguage(code);
                    model.Refresh();
                    Assert.Equal(Loc.Get("Shell.NoMatches"), empty.Text);
                    Assert.Equal("no matching conversation", model.Search);
                }
            });
        }
        finally { app.SetLanguage(original); }
    }

    [AvaloniaFact]
    public async Task TranslatedNavigationKeepsRouteCommandsAndUserChatTitle()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                var model = window.Model;
                var chat = host.CreateChat("default", "Settings", "codex");
                model.SelectChat(chat);
                const string draft = "New chat · {0} · 消息";
                model.Draft = draft;
                var links = window.GetVisualDescendants().OfType<Sidebar>().Single()
                    .GetVisualDescendants().OfType<Button>().Where(b => b.Tag is string)
                    .ToDictionary(b => (string)b.Tag!);
                var navigate = model.NavigateCommand;
                var schedules = links["Schedules"];
                schedules.Command!.Execute(schedules.CommandParameter);
                var title = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Text == model.Header && Equals(ToolTip.GetTip(t), model.Header));
                foreach (string code in NavigationLanguages)
                {
                    app.SetLanguage(code);
                    model.Refresh();
                    await UntilAsync(() => title.Text == Loc.PageTitle("Schedules"));
                    Assert.Equal("Schedules", model.Page);
                    Assert.Equal(Loc.Get("Navigation.Schedules"), model.Header);
                    Assert.Equal(model.Header, ToolTip.GetTip(title));
                    Assert.Contains("active", schedules.Classes);
                    Assert.Equal(chat.Id, model.Chat?.Id);
                    Assert.Equal(draft, model.Draft);
                    foreach (var (route, link) in links)
                    {
                        Assert.Equal(route, link.Tag);
                        Assert.Equal(route, link.CommandParameter);
                        Assert.Same(navigate, link.Command);
                        Assert.Contains(link.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Loc.PageTitle(route));
                    }
                }
                navigate.Execute("Chat");
                Assert.Equal("Chat", model.Page);
                Assert.Equal(chat.Name, title.Text);
                Assert.Equal(draft, Element<TextBox>(window, "ComposerInput").Text);
            });
        }
        finally { app.SetLanguage(original); }
    }

    [AvaloniaFact]
    public async Task PinnedAndArchivedChatActionsAndToolModesStayBoundAcrossLanguages()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                var model = window.Model;
                var chat = host.CreateChat("default", "Settings", "codex");
                model.SelectChat(chat);
                const string draft = "Pin chat · {0}";
                model.Draft = draft;
                var pin = model.PinCommand;
                var archive = model.ArchiveCommand;
                var toggle = Element<Button>(window, "ToggleTools");
                var tools = model.ToggleToolsCommand;
                var changed = new HashSet<string?>();
                model.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
                tools.Execute(null);
                foreach (string code in NavigationLanguages)
                {
                    changed.Clear();
                    app.SetLanguage(code);
                    model.Refresh();
                    Assert.Contains(nameof(model.PinLabel), changed);
                    Assert.Contains(nameof(model.ArchiveLabel), changed);
                    Assert.Same(pin, model.PinCommand);
                    Assert.Same(archive, model.ArchiveCommand);
                    Assert.Same(tools, toggle.Command);
                    Assert.Equal("Chat", model.Page);
                    Assert.Equal(chat.Id, model.Chat?.Id);
                    Assert.Equal(chat.Name, model.Header);
                    Assert.Equal(draft, model.Draft);
                    Assert.Equal(Loc.Get("Shell.Pin"), model.PinLabel);
                    Assert.Equal(Loc.Get("Shell.Archive"), model.ArchiveLabel);
                    Assert.True(model.PlainChat);
                    Assert.Equal(Loc.Get("Shell.ChatOnly"), toggle.Content);
                    Assert.Equal(Loc.Get("Shell.UseScroll"), ToolTip.GetTip(toggle));
                    tools.Execute(null);
                    Assert.True(model.ScrollOnly);
                    Assert.Equal(Loc.Get("Shell.ScrollOnly"), toggle.Content);
                    Assert.Equal(Loc.Get("Shell.RestoreTools"), ToolTip.GetTip(toggle));
                    tools.Execute(null);
                    Assert.Equal(Loc.Get("Shell.ToolsOn"), toggle.Content);
                    Assert.Equal(Loc.Get("Shell.UseChat"), ToolTip.GetTip(toggle));
                    tools.Execute(null);
                }

                pin.Execute(null);
                await archive.ExecuteAsync(null);
                model.ShowArchived = true;
                model.SelectChat(host.Chat(chat.Id));
                foreach (string code in NavigationLanguages)
                {
                    app.SetLanguage(code);
                    model.Refresh();
                    Assert.Equal(chat.Id, model.Chat?.Id);
                    Assert.Equal(chat.Name, model.Header);
                    Assert.True(model.Archived);
                    Assert.True(model.Chat!.Pinned);
                    Assert.Equal(Loc.Get("Shell.Archived"), model.HistoryHeading);
                    Assert.Equal(Loc.Get("Shell.Unpin"), model.PinLabel);
                    Assert.Equal(Loc.Get("Shell.Restore"), model.ArchiveLabel);
                }
            });
        }
        finally { app.SetLanguage(original); }
    }

    [AvaloniaFact]
    public async Task TranslatedModeNoticesKeepLiteralDraftAndCommandPrefixes()
    {
        var app = Assert.IsType<App>(Application.Current);
        var original = Loc.Language;
        try
        {
            await WithWindowAsync(async (window, host) =>
            {
                var model = window.Model;
                const string draft = "Tools on · {0} · 測試";
                var prompt = model.PromptCommand;
                foreach (string code in NavigationLanguages)
                {
                    app.SetLanguage(code);
                    model.Refresh();
                    model.Draft = draft;
                    model.ToggleToolsCommand.Execute(null);
                    model.PrepareMode("goal");
                    Assert.Equal(Loc.Format("ChatActions.ModeNeedsTools", Loc.Get("Shell.ToolsOn")), model.Notice);
                    Assert.Equal(draft, model.Draft);
                    model.PrepareSkill("file_reader");
                    Assert.Equal(Loc.Format("ChatActions.SkillNeedsTools", Loc.Get("Shell.ToolsOn")), model.Notice);
                    Assert.Equal(draft, model.Draft);
                    model.ToggleToolsCommand.Execute(null);
                    model.ToggleToolsCommand.Execute(null);
                    model.PrepareMode("goal");
                    Assert.Equal("/goal " + draft, model.Draft);
                    model.PrepareMode("mission");
                    Assert.Equal("/mission " + draft, model.Draft);
                    model.Draft = draft;
                    model.PrepareSkill("file_reader");
                    Assert.Equal("/[file_reader] " + draft, model.Draft);
                    model.SkillOnly = true;
                    Assert.Equal(Loc.Get("Chat.SkillOnly"), model.ToolLabel);
                    model.ToggleToolsCommand.Execute(null);
                    Assert.Equal(Loc.Get("Shell.SkillHint"), model.Notice);
                    Assert.Same(prompt, model.PromptCommand);
                }
                Assert.Null(model.Chat);
                Assert.Empty(host.Store.Chats(model.Agent.Id));
            });
        }
        finally { app.SetLanguage(original); }
    }
}
