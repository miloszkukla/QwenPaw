using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.Views;
using QwenPaw.Host;
using QwenPaw.Kanban;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

[assembly: AvaloniaTestApplication(typeof(QwenPaw.Desktop.Tests.TestApplication))]

namespace QwenPaw.Desktop.Tests;

public static class TestApplication
{
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .WithInterFont()
        .UseSkia()
        .UseHarfBuzz()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed partial class WindowTests
{
    [AvaloniaTheory]
    [InlineData(800, 620, false)]
    [InlineData(1280, 820, false)]
    [InlineData(1280, 820, true)]
    [InlineData(1920, 1080, false)]
    public async Task WelcomeIsReadyForKeyboardInput(int width, int height, bool dark)
    {
        await WithWindowAsync(async (window, _) =>
        {
            window.Width = width;
            window.Height = height;
            window.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            await DrawAsync(window, $"welcome-{width}" + (dark ? "-dark" : ""));
            Assert.Equal(width >= 910, window.Model.SidebarOpen);
            Assert.True(window.Model.Welcome);
            var composer = Element<TextBox>(window, "ComposerInput");
            Assert.True(composer.IsEffectivelyVisible);
            Assert.True(composer.Bounds.Width > 320);
            composer.Focus();
            window.KeyTextInput("A keyboard request");
            Assert.Equal("A keyboard request", window.Model.Draft);
            Assert.True(Element<Button>(window, "Send").IsEnabled);
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.Shift);
            Assert.True(window.Model.Welcome);
            Assert.Contains('\n', window.Model.Draft);
        });
    }

    [AvaloniaFact]
    public async Task ChatStreamsPersistsForksAndRetainsDrafts()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            model.Draft = "Summarize the project milestones";
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            Assert.False(model.Error, model.Notice);
            Assert.Equal(2, model.Messages.Count);
            var reply = model.Messages.Last();
            Assert.Contains("Ready for review", reply.Content);
            Assert.DoesNotContain("⟦", reply.Content);
            Assert.Contains("⟦", reply.Raw.Text);
            await DrawAsync(window, "chat");
            var rendered = Assert.Single(window.GetVisualDescendants().OfType<MessageMarkdown>(), t => t.IsEffectivelyVisible);
            Assert.Contains(rendered.GetVisualDescendants().OfType<SelectableTextBlock>(),
                block => block.Inlines?.OfType<Run>().Any(r => r.Text == "Ready for review") == true && block.FontSize > 15);
            var original = model.Chat!;
            model.Draft = "Keep this draft";
            model.NewChat();
            Assert.True(model.Welcome);
            Assert.Equal("", model.Draft);
            model.SelectChat(original);
            Assert.Equal("Keep this draft", model.Draft);
            model.ForkCommand.Execute(model.Messages.Last());
            Assert.NotEqual(original.Id, model.Chat!.Id);
            Assert.Equal(original.Id, model.Chat.ParentChatId);
            Assert.Equal("", model.Draft);
            Assert.Equal(2, model.Messages.Count);
        });
    }

    [AvaloniaFact]
    public async Task ChoosingASkillStagesTheDraftAndLoadsItOnlyOnSend()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            model.ChooseProviderCommand.Execute(host.Provider("codex"));
            model.Draft = "Summarize this document";
            model.Navigate("Skills");
            Button? Use() => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == "Use in chat" && b.IsEffectivelyVisible);
            await UntilAsync(() => Use() != null);
            Use()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => model.Draft.StartsWith("/[", StringComparison.Ordinal));
            Assert.Equal("/[file_reader] Summarize this document", model.Draft);
            Assert.Null(model.Chat);
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            Assert.False(model.Error, model.Notice);
            Assert.NotNull(model.Chat);
            var history = host.Store.History(model.Chat.Id);
            Assert.Equal("/[file_reader] Summarize this document", history.First().Text);
            Assert.Single(history, m => m.ToolName == "read_skill" && !m.IsError);
            await DrawAsync(window, "skill-chat");
        });
    }

    [AvaloniaFact]
    public async Task SkillOnlyStaysWithTheDraftAndDoesNotPersistAfterSend()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var model = window.Model;
            var chat = host.CreateChat("default", "Summary", "codex");
            model.SelectChat(chat);
            model.PrepareSkill("file_reader");
            model.Draft += "Summarize the attached file";
            await DrawAsync(window, "skill-choice");
            var choice = Element<CheckBox>(window, "SkillOnly");
            Assert.True(choice.IsEffectivelyVisible);
            choice.IsChecked = true;
            Assert.True(model.SkillOnly);
            model.NewChat();
            Assert.False(model.SkillOnly);
            model.SelectChat(chat);
            Assert.True(model.SkillOnly);
            Assert.Equal("Skill only", model.ToolLabel);
            await model.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !model.Busy);
            Assert.False(model.Error, model.Notice);
            Assert.Empty(loop.Last!.Tools);
            Assert.Single(loop.Last.History, m => m.ToolName == "read_skill");
            Assert.False(model.SkillOnly);
            Assert.Equal("Tools on", model.ToolLabel);
        }, loop);
    }

    [AvaloniaFact]
    public async Task ScrollPanelCanCompactAndRecoverArchivedText()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "Project decision", "codex");
            new ScrollOptions(GenerateSummaries: false).Save(host.Store, "default");
            host.Store.Append(chat.Id, new(Role.User, "Please save the project code ORCHID-31415."));
            host.Store.Append(chat.Id, new(Role.Assistant, "Saved.\n⟦ project code | saved ⟧"));
            host.Store.Append(chat.Id, new(Role.User, "Show me the next step."));
            host.Store.Append(chat.Id, new(Role.Assistant, "Review the release checklist."));
            window.Model.SelectChat(chat);
            window.Model.ToggleContextCommand.Execute(null);
            var panel = window.Model.Context;
            await panel.CompactCommand.ExecuteAsync(null);
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Equal(2, panel.State.EvictedRows);
            panel.Search = "1-2";
            await panel.RecallCommand.ExecuteAsync("expand");
            Assert.Contains("ORCHID-31415", panel.Results);
            Assert.DoesNotContain("session_id=", panel.Results);
            Assert.DoesNotContain("⟦", panel.Results);
            Assert.Equal(4, host.Store.History(chat.Id).Count);
            await UntilAsync(() => panel.HasEstimate);
            await DrawAsync(window, "scroll");
            await panel.RecallCommand.ExecuteAsync("sql");
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Contains("role · user", panel.Results);
            Assert.Contains("messages · 2", panel.Results);
            Assert.False(panel.More);
        });
    }

    [AvaloniaTheory]
    [InlineData("Workspace", "Checkpoints", "Take snapshot")]
    [InlineData("Workspace", "Memory", "Capture chat")]
    [InlineData("Models", "Embeddings", "Test connection")]
    [InlineData("Models", "Voice", "Save voice settings")]
    [InlineData("Apps", "Data", "Import CSV")]
    [InlineData("Apps", "Documents", "Create document")]
    [InlineData("Apps", "Agent queues", "View board")]
    [InlineData("Connections", "Browser", "Enable for this session")]
    [InlineData("Schedules", "Heartbeat", "Save heartbeat")]
    [InlineData("Schedules", "Memory tasks", "Set schedule")]
    [InlineData("Schedules", "Proactive", "Back to chat")]
    [InlineData("Connections", "Web tools", "Save web settings")]
    [InlineData("Connections", "Channels", "Start listener")]
    [InlineData("Connections", "Mailbox", "Save mailbox")]
    [InlineData("Models", "Context", "Test and enable")]
    [InlineData("Workspace", "Security", "Save protection")]
    [InlineData("Workspace", "Persona", "Save persona")]
    [InlineData("Connections", "Plugins", "Copy path")]
    [InlineData("Skills", "Catalog", "Search catalog")]
    [InlineData("Connections", "Chrome", "Start pairing")]
    [InlineData("Inbox", "Unread", "Mark all as read")]
    public async Task SwitchesToSecondaryView(string page, string tab, string expected)
    {
        await WithWindowAsync(async (window, _) =>
        {
            window.Width = 800;
            window.Height = 650;
            window.Model.Navigate(page);
            await DrawAsync(window, "compact-" + page);
            var view = Assert.Single(window.GetVisualDescendants().OfType<ManagementPage>());
            var button = view.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == tab);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.Model.Error || view.GetVisualDescendants().OfType<Button>()
                .Any(b => b.Content?.ToString() == expected && b.IsEffectivelyVisible));
            await DrawAsync(window, "tab-" + tab.Replace(' ', '-'));
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Contains(view.GetVisualDescendants().OfType<Button>(),
                b => b.Content?.ToString() == expected && b.IsEffectivelyVisible);
        });
    }

    [AvaloniaFact]
    public async Task ChatOnlyHasNoToolsOrWorkspaceAndDoesNotMutateTheAgent()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var shell = window.Model;
            shell.ChooseProviderCommand.Execute(host.Provider("codex"));
            await host.Workspace(shell.Agent.Id).WriteMemoryAsync("UNRELATED_SENTINEL", TestContext.Current.CancellationToken);
            window.UpdateLayout();
            var toggle = Element<Button>(window, "ToggleTools");
            var point = toggle.TranslatePoint(new Point(toggle.Bounds.Width / 2, toggle.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.True(shell.PlainChat);
            shell.Draft = "A short request";
            await shell.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !shell.Busy);
            Assert.False(shell.Error, shell.Notice);
            Assert.Empty(loop.Last!.Tools);
            Assert.Null(loop.Last.RefreshContext);
            Assert.DoesNotContain(loop.Last.History, x => x.Text.Contains("UNRELATED_SENTINEL"));
            Assert.True(host.CurrentAgent.ToolsEnabled);
            shell.ToggleToolsCommand.Execute(null);
            Assert.True(shell.ScrollOnly);
            shell.Draft = "A history request";
            await shell.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !shell.Busy);
            Assert.False(shell.Error, shell.Notice);
            Assert.NotNull(loop.Last.RefreshContext);
            Assert.Equal("recall_history", Assert.Single(loop.Last.Tools).Name);
            Assert.DoesNotContain(loop.Last.History, x => x.Text.Contains("UNRELATED_SENTINEL"));
            shell.ToggleToolsCommand.Execute(null);
            Assert.False(shell.ScrollOnly || shell.PlainChat);
        }, loop);
    }

    [AvaloniaFact]
    public async Task ConfirmedClearUpdatesTheVisibleChatAndResetsScrollImmediately()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var shell = window.Model;
            shell.ChooseProviderCommand.Execute(host.Provider("codex"));
            shell.Draft = "A short request";
            await shell.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !shell.Busy);
            Assert.NotEmpty(shell.Messages);
            var chat = shell.Chat!;
            Assert.NotNull(host.Store.Setting("scroll:" + chat.Id));
            shell.Draft = "/clear --confirm";
            await shell.SendCommand.ExecuteAsync(null);
            Assert.False(shell.Error, shell.Notice);
            Assert.Empty(shell.Messages);
            Assert.True(shell.Welcome);
            Assert.Equal(chat.Id, shell.Chat!.Id);
            Assert.Null(host.Store.Setting("scroll:" + chat.Id));
            Assert.Single(host.Store.Runs(chat.Id));
        });
    }

    [AvaloniaFact]
    public async Task AdvisorFollowsOnlyItsChatAndUsesTheConfiguredWorker()
    {
        var loop = new MockLoop();
        await WithWindowAsync(async (window, host) =>
        {
            var shell = window.Model;
            host.SaveAdvice(shell.Agent.Id, new(true, AdvisorProviderId: "codex", WorkerProviderId: "ollama"));
            shell.Draft = "Plan a release.";
            shell.PrepareMode("advisor");
            Assert.Equal("/advisor Plan a release.", shell.Draft);
            await shell.SendCommand.ExecuteAsync(null);
            await UntilAsync(() => !shell.Busy);
            Assert.False(shell.Error, shell.Notice);
            Assert.True(shell.HasAdvisor);
            Assert.Equal("ollama", loop.Last!.Provider.Id);
            Assert.Contains(loop.Last.History, m => m.ContextTag == "advisor_plan");
            Assert.Contains("codex", shell.AdvisorLabel);
            Assert.Contains("ollama", shell.AdvisorLabel);
            await DrawAsync(window, "advisor-chat");
            var chat = shell.Chat!;
            shell.NewChat();
            Assert.False(shell.HasAdvisor);
            Assert.NotNull(host.ActiveAdvisor(chat));
            shell.Draft = "/advisor on";
            await shell.SendCommand.ExecuteAsync(null);
            Assert.True(shell.HasAdvisor);
            Assert.NotEqual(chat.Id, shell.Chat!.Id);
            shell.EndAdviceCommand.Execute(null);
            Assert.False(shell.HasAdvisor);
            Assert.NotNull(host.ActiveAdvisor(chat));
        }, loop);
    }

    [AvaloniaFact]
    public async Task CreatorKeepsDraftsSeparateFromApprovedShotsAndRendersEveryTab()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var token = TestContext.Current.CancellationToken;
            var creator = host.Creator("default");
            var p = await creator.CreateAsync("Field journal", "A guide to urban gardens", cancellationToken: token);
            p = await creator.AddAssetAsync(p.Id, "garden.png", Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="), token);
            p = await creator.ApplyAsync(p.Id, new(Script: "The garden wakes before the city.",
                Timeline: [new(p.Assets[0].Id, 4000, Caption: "A rooftop garden")]), p.Version, token);
            p = await creator.ProposeAsync(p.Id, "A shorter opening", new(Script: "Morning in the garden."), p.Version, token);
            window.Width = 800;
            window.Height = 650;
            window.Model.Navigate("Creator");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Content?.ToString() == text);
            async Task ClickAsync(string text, string expected)
            {
                await UntilAsync(() => { window.UpdateLayout(); return Find(text) != null; });
                Find(text)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await UntilAsync(() => { window.UpdateLayout(); return Find(expected) != null || window.Model.Error; });
                Assert.False(window.Model.Error, window.Model.Notice);
                await DrawAsync(window, "creator-" + text.Replace(' ', '-'));
            }
            await ClickAsync("Open project", "Edit project");
            await ClickAsync("Assets", "Import asset");
            Find("Generate media")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var request = Assert.Single(window.OwnedWindows.OfType<Window>());
            await DrawAsync(request, "creator-generate");
            var form = request.GetVisualDescendants().ToList();
            form.OfType<TextBox>().Single(b => AutomationProperties.GetName(b) == "Prompt").Text = "Preview only";
            form.OfType<CheckBox>().Single(c => c.Content?.ToString()?.Contains("garden.png") == true).IsChecked = true;
            form.OfType<Button>().Single(b => b.Content?.ToString() == "Review request")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.OfType<Window>().Any(w => w.Title == "Review generation") || window.Model.Error);
            Assert.False(window.Model.Error, window.Model.Notice);
            var review = Assert.Single(window.OwnedWindows.OfType<Window>());
            await DrawAsync(review, "creator-confirm");
            var rendered = review.GetVisualDescendants().OfType<SelectableTextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("Preview only", rendered);
            Assert.Contains("https://api.openai.com/v1/images/edits", rendered);
            Assert.Contains(rendered, t => t?.Contains("garden.png") == true);
            review.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Cancel")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count == 0);
            Assert.Single((await creator.GetAsync(p.Id, token)).Assets);
            await ClickAsync("Timeline", "Add shot");
            await ClickAsync("Review", "Review changes");
            await ClickAsync("Versions", "Review and restore");
            Assert.Equal("The garden wakes before the city.", (await creator.GetAsync(p.Id, token)).Script);
        });
    }

    [AvaloniaFact]
    public async Task ExternalAgentsCanBeTrustedForOneSessionAndDisconnectedWithoutLaunchingAnyProgram()
    {
        await WithWindowAsync(async (window, host) =>
        {
            host.SaveRunners("default", "", [new("reviewer", new(Environment.ProcessPath!, host.Workspace("default").Root))]);
            window.Width = 800;
            window.Height = 720;
            window.Model.Navigate("Connections");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Content?.ToString() == text);
            await UntilAsync(() => Find("ACP") != null);
            Find("ACP")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Connect runners") != null);
            Assert.Empty(host.ConnectedRunners("default"));
            Find("Connect runners")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            var runner = dialog.GetVisualDescendants().OfType<CheckBox>().Single(c => c.Content?.ToString() == "reviewer");
            Assert.False(runner.IsChecked);
            runner.IsChecked = true;
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Connect")
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Disconnect ACP") != null);
            Assert.Equal(["reviewer"], host.ConnectedRunners("default"));
            Find("Disconnect ACP")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Connect runners") != null);
            Assert.Empty(host.ConnectedRunners("default"));
        });
    }

    [AvaloniaFact]
    public async Task ComputerControlStartsDisabledAndReportsUnsupportedHostsWithoutOfferingSetup()
    {
        await WithWindowAsync(async (window, _) =>
        {
            Assert.False(window.Model.CanUseComputer);
            window.Model.Navigate("Connections");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text && b.IsEffectivelyVisible);
            await UntilAsync(() => Find("Computer") != null);
            Find("Computer")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(b => b.Text == "Computer use" && b.IsEffectivelyVisible));
            Assert.Equal(ComputerUse.ComputerUseController.PlatformSupported, Find("Enable for this session") != null);
            Assert.False(window.Model.CanUseComputer);
        });
    }

    [AvaloniaFact]
    public async Task DesktopApprovalShowsTheExactRequestAndCancellingClosesItWithoutConsent()
    {
        await WithWindowAsync(async (window, _) =>
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            const string text = "Observation · Sample window 731";
            var answer = Task.Run(() => window.Model.Actions.ReviewDesktopAsync("Allow this application once?", text,
                stop.Token), TestContext.Current.CancellationToken);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var prompt = Assert.Single(window.OwnedWindows.OfType<Window>());
            await UntilAsync(() => prompt.GetVisualDescendants().OfType<SelectableTextBlock>().Any(b => b.Text == text));
            Assert.DoesNotContain(prompt.GetVisualDescendants().OfType<Button>(), b => b.IsDefault);
            await stop.CancelAsync();
            await UntilAsync(() => answer.IsCompleted && window.OwnedWindows.Count == 0);
            Assert.False(await answer);
        });
    }

    [AvaloniaFact]
    public async Task ApprovedDeliveryAppearsInTheActiveChatAndTheOwnerCanRemoveOnlyTheCopy()
    {
        var loop = new MockLoop { Call = new("report", "send_file_to_user", """{"file_path":"totals.md"}""") };
        await WithWindowAsync(async (window, host) =>
        {
            var token = TestContext.Current.CancellationToken;
            var shell = window.Model;
            Button? Find(Window owner, string content) => owner.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.IsEffectivelyVisible && b.Content?.ToString() == content);
            async Task ClickAsync(Window owner, string label)
            {
                await UntilAsync(() => Find(owner, label) is { IsEnabled: true });
                Find(owner, label)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            await host.Workspace("default").WriteTextAsync("totals.md", "Monthly report", token);
            shell.Navigate("Workspace");
            await ClickAsync(window, "Security");
            await ClickAsync(window, "Enable media tools");
            await UntilAsync(() => host.MediaToolsEnabled("default"));
            var chat = host.CreateChat("default");
            shell.SelectChat(chat);
            Assert.False(shell.HasReceived);
            var run = host.Runtime.Start(chat.Id, "Deliver totals");
            shell.SelectChat(chat);
            await UntilAsync(() => shell.Approval != null);
            shell.DecideCommand.Execute("allow");
            await UntilAsync(() => run.Completion.IsCompleted && !shell.Busy);
            Assert.True(shell.HasReceived);
            var opened = shell.ReceivedFilesCommand.ExecuteAsync(null);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            await UntilAsync(() => Find(dialog, "Save copy") != null);
            Assert.Contains(dialog.GetVisualDescendants().OfType<SelectableTextBlock>(), t => t.Text == "totals.md");
            await DrawAsync(dialog, "received");
            await ClickAsync(dialog, "Remove");
            await UntilAsync(() => dialog.OwnedWindows.Count > 0);
            await ClickAsync(Assert.Single(dialog.OwnedWindows.OfType<Window>()), "Remove");
            await UntilAsync(() => !shell.HasReceived);
            await ClickAsync(dialog, "Close");
            await opened;
            Assert.Empty(host.ReceivedFiles(chat.Id));
            Assert.Equal("Monthly report", await host.Workspace("default").ReadTextAsync("totals.md", token));
        }, loop);
    }

    [AvaloniaFact]
    public async Task BatchToolsAreOptInForTheSelectedAgent()
    {
        await WithWindowAsync(async (window, host) =>
        {
            window.Model.Navigate("Goals and missions");
            CheckBox? Batches() => window.GetVisualDescendants().OfType<CheckBox>()
                .FirstOrDefault(c => c.Content?.ToString()?.StartsWith("Allow tool batches", StringComparison.Ordinal) == true);
            await UntilAsync(() => Batches() != null);
            Assert.False(Batches()!.IsChecked);
            Batches()!.IsChecked = true;
            var save = window.GetVisualDescendants().OfType<Button>()
                .Single(b => b.IsEffectivelyVisible && b.Content?.ToString() == "Save settings");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Loops.LoopOptions.Load(host.Store, "default").ToolBatches);
            Assert.True(Loops.LoopOptions.Load(host.Store, "default").Repetition);
        });
    }

    [AvaloniaFact]
    public async Task EarlierMessagesRemainReachableBeyondTheStorePageSize()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "A long chat");
            await Task.Run(() =>
            {
                for (int i = 0; i < 1007; i++) host.Store.Append(chat.Id, new(Role.User, "Message " + i));
            }, TestContext.Current.CancellationToken);
            window.Model.SelectChat(chat);
            Assert.Equal(50, window.Model.Messages.Count);
            for (int i = 0; i < 20; i++) window.Model.MoreMessagesCommand.Execute(null);
            Assert.False(window.Model.HasPrevious);
            Assert.Equal(1007, window.Model.Messages.Count);
            Assert.Equal("Message 0", window.Model.Messages[0].Content);
            Assert.Equal("Message 1006", window.Model.Messages[^1].Content);
        });
    }

    [AvaloniaTheory]
    [InlineData("Models")]
    [InlineData("Apps")]
    [InlineData("Goals and missions")]
    [InlineData("Creator")]
    [InlineData("Agents")]
    [InlineData("Workspace")]
    [InlineData("Inbox")]
    [InlineData("Skills")]
    [InlineData("Connections")]
    [InlineData("Schedules")]
    [InlineData("Coding")]
    [InlineData("Settings")]
    public async Task ManagementPagesRender(string page)
    {
        await WithWindowAsync(async (window, _) =>
        {
            window.Model.Navigate(page);
            await DrawAsync(window, page.ToLowerInvariant());
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Equal(page, window.Model.Page);
            window.Model.Navigate("Chat");
            Assert.True(window.Model.InChat);
        });
    }

    [AvaloniaFact]
    public async Task NativeAppsDisplayReviewedCardsAndQueryASnapshot()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var token = TestContext.Current.CancellationToken;
            host.Board.Create("Draft release notes", "Collect highlights for the release.");
            host.Board.Create("Compare model settings", "Compare context sizes.", "default");
            var review = host.Board.Create("Review the release checklist", "Verify the open items.", "default");
            host.Board.Run(review.Id);
            await UntilAsync(() => host.Board.Get(review.Id).Column == KanbanColumn.Review);
            var csv = Path.Combine(host.Root, "sales.csv");
            await File.WriteAllTextAsync(csv, "City,January,February\nOslo,24,31\nLisbon,42,37\nPrague,38,53", token);
            await host.Data("default").ImportCsvAsync("sales", csv, cancellationToken: token);
            window.Model.Navigate("Apps");
            await DrawAsync(window, "board");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text);
            Assert.NotNull(Find("Accept result"));
            Find("Accept result")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => host.Board.Get(review.Id).Column == KanbanColumn.Done);
            Find("Data")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Run query") != null);
            Find("Run query")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Save CSV") != null);
            await DrawAsync(window, "sales");
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Equal(3, Assert.Single(await host.Data("default").HistoryAsync("sales", token)).RowCount);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), b => b.Text == "Lisbon");
            Find("Chart")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await DrawAsync(window, "sales-chart");
            var plot = Element<DataChart>(window, "ResultChart");
            Assert.True(plot.IsEffectivelyVisible && plot.Bounds.Width > 400);
            Assert.Equal(Data.DataFormat.Bar, plot.Format);
            Assert.True(plot.Focus());
            window.KeyPressQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            window.KeyReleaseQwerty(PhysicalKey.ArrowRight, RawInputModifiers.None);
            Assert.Equal(0, plot.SelectedIndex);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.StartsWith("Oslo · 31") == true);
            ComboBox Choice(string label) => window.GetVisualDescendants().OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box) == label);
            Choice("Chart type").SelectedItem = "Line";
            window.Width = 800;
            window.Height = 650;
            window.RequestedThemeVariant = ThemeVariant.Dark;
            await DrawAsync(window, "sales-line");
            var line = Element<DataChart>(window, "ResultChart");
            Assert.Equal(Data.DataFormat.Line, line.Format);
            Assert.True(line.TranslatePoint(default, window)!.Value.Y + line.Bounds.Height <= window.Bounds.Height);
            Choice("Values").SelectedItem = "City";
            await UntilAsync(() => Find("Save SVG")?.IsEnabled == false);
            Assert.DoesNotContain(window.GetVisualDescendants(), child => child is DataChart);
            Choice("Values").SelectedItem = "January";
            await UntilAsync(() => Find("Save SVG")?.IsEnabled == true);
            Find("Table")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(Find("Save CSV")!.IsEffectivelyVisible);
            Assert.Single(await host.Data("default").HistoryAsync("sales", token));
        });
    }

    [AvaloniaFact]
    public async Task MobileSettingsNeverEnrollAnEmptyProfileOnTheirOwn()
    {
        await WithWindowAsync(async (window, host) =>
        {
            window.Width = 800;
            window.Height = 650;
            window.Model.Navigate("Connections");
            Button? Tab() => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == "Mobile" && b.IsEffectivelyVisible);
            await UntilAsync(() => Tab() != null);
            Tab()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>()
                .Any(b => b.Text == "Mobile access" && b.IsEffectivelyVisible));
            await DrawAsync(window, "mobile-settings");
            Assert.False(File.Exists(Path.Combine(host.Root, "mobile", "binding.bin")));
            Assert.Empty(host.Store.Chats("default"));
            Assert.Empty(window.OwnedWindows);
        });
    }

    [AvaloniaFact]
    public async Task MobileChatShowsItsTranscriptWithoutAWorkspaceComposer()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = ChatSpec.Create("default", "Mobile notes", userId: "test-phone", channel: "mobile", source: "mobile")
                with { ProviderId = "codex" };
            host.Store.SaveChat(chat);
            host.Store.Append(chat.Id, new(Role.User, "Sent from a phone"));
            host.Store.Append(chat.Id, new(Role.Assistant, "Received."));
            window.Model.SelectChat(chat);
            await DrawAsync(window, "mobile-chat");
            Assert.False(window.Model.Welcome);
            Assert.False(window.Model.HasComposer);
            Assert.False(Element<TextBox>(window, "ComposerInput").IsEffectivelyVisible);
            Assert.All(window.Model.Messages, message =>
            {
                Assert.False(message.CanReuse);
                Assert.False(message.CanFork);
            });
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), b =>
                b.IsEffectivelyVisible && AutomationProperties.GetName(b) is "Fork from here" or "Reuse message");
            window.Model.Draft = "Do not send";
            Assert.False(window.Model.CanSend);
            Assert.Equal(2, window.Model.Messages.Count);
            window.Model.NewChat();
            Assert.True(window.Model.HasComposer);
        });
    }

    [AvaloniaFact]
    public async Task GenerationDialogKeepsInvalidInputOpenAndSavesTheCorrectedValue()
    {
        await WithWindowAsync(async (window, host) =>
        {
            window.Width = 1100;
            window.Height = 780;
            window.Model.Navigate("Models");
            await DrawAsync(window, "provider-list");
            Button? Generation() => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == "Generation" && b.IsEffectivelyVisible);
            await UntilAsync(() => Generation() != null);
            Generation()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            await DrawAsync(dialog, "generation");
            var topP = dialog.GetVisualDescendants().OfType<TextBox>()
                .Single(c => AutomationProperties.GetName(c) == "Top P");
            var save = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Save");
            topP.Text = "0";
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dialog.IsVisible);
            Assert.Contains(dialog.GetVisualDescendants().OfType<TextBlock>(),
                c => c.IsEffectivelyVisible && c.Text?.Contains("top_p") == true);
            Assert.DoesNotContain(host.Store.Providers(), p => p.TopP.HasValue);
            topP.Text = "0.85";
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => host.Store.Providers().Any(p => p.TopP == .85) || window.Model.Error);
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Single(host.Store.Providers(), p => p.TopP == .85);
            Assert.Empty(window.OwnedWindows);
        });
    }

    [AvaloniaFact]
    public async Task DecisionModelNeedsExplicitOptInAndCanSwitchBackToALoopbackService()
    {
        await WithWindowAsync(async (window, host) =>
        {
            host.Store.SetSetting("decision-model:default", System.Text.Json.JsonSerializer.Serialize(
                PawHost.ManagedDecisionDefaults, PawHost.Json));
            window.Width = 1050;
            window.Height = 830;
            window.Model.Navigate("Models");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text && b.IsEffectivelyVisible);
            await UntilAsync(() => Find("Context") != null);
            Find("Context")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Expander? Panel() => window.GetVisualDescendants().OfType<Expander>()
                .FirstOrDefault(x => x.Header?.ToString() == "Piccolo settings");
            await UntilAsync(() => Panel() != null);
            var panel = Panel()!;
            panel.IsExpanded = true;
            await UntilAsync(() => Find("Test saved model") != null);
            var toggle = panel.GetVisualDescendants().OfType<CheckBox>().Single(c =>
                c.Content?.ToString() == "Use the managed Piccolo 4B model");
            Assert.True(toggle.IsChecked);
            toggle.IsChecked = false;
            TextBox Field(string text) => panel.GetVisualDescendants().OfType<TextBox>()
                .Single(c => AutomationProperties.GetName(c) == text);
            Field("Loopback service").Text = "http://127.0.0.1:8001";
            Field("Model alias").Text = "piccolo";
            Assert.Equal("7", Field("Review timeout (s)").Text);
            Assert.Equal("30", Field("Compaction timeout (s)").Text);
            Field("Loopback service").BringIntoView();
            await DrawAsync(window, "decision");
            Find("Save decision model")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => host.DecisionModel("default")?.BaseUrl != null || window.Model.Error);
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.False(host.Models.IsPiccoloRunning);
            Assert.Equal("http://127.0.0.1:8001", host.DecisionModel("default")!.BaseUrl);
            Assert.False(host.DecisionModel("default")!.ReviewEnabled);
            Assert.False(host.DecisionModel("default")!.CompactionEnabled);
        });
    }

    [AvaloniaFact]
    public async Task ChannelPickerSavesVoiceConfigurationWithoutOpeningAListener()
    {
        await WithWindowAsync(async (window, host) =>
        {
            window.Width = 1050;
            window.Height = 800;
            window.Model.Navigate("Connections");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text && b.IsEffectivelyVisible);
            await UntilAsync(() => Find("Channels") != null);
            Find("Channels")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            ComboBox? Picker(string name) => window.GetVisualDescendants().OfType<ComboBox>()
                .FirstOrDefault(c => AutomationProperties.GetName(c) == name);
            await UntilAsync(() => Picker("Channel") != null);
            Assert.Equal(18, Picker("Channel")!.ItemCount);
            Picker("Channel")!.SelectedItem = "Twilio Voice";
            TextBox? Field(string label) => window.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(c => AutomationProperties.GetName(c) == label);
            await UntilAsync(() => Field("Public HTTPS proxy URL") != null);
            Field("Allowed sender IDs")!.Text = "+12025550120";
            Field("Conversation IDs")!.Text = "+12025550121";
            Field("Public HTTPS proxy URL")!.Text = "https://example.org/proxy";
            Assert.Equal("8080", Field("Loopback HTTP port")!.Text);
            await DrawAsync(window, "channel-voice");
            Find("Save")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => host.Channel("default", "voice").Server != null || window.Model.Error);
            Assert.False(window.Model.Error, window.Model.Notice);
            Assert.Null(host.ListeningAgent("voice"));
            Assert.Equal("https://example.org/proxy", host.Channel("default", "voice").Server);
            await UntilAsync(() => Picker("Channel") != null);
            Picker("Channel")!.SelectedItem = "SIP gateway";
            await UntilAsync(() => Picker("Audio calls") != null);
            Assert.Equal(0, Picker("Audio calls")!.SelectedIndex);
            Picker("Audio calls")!.SelectedIndex = 2;
            Assert.True(Field("Trusted speech executable")!.IsEffectivelyVisible);
            await DrawAsync(window, "channel-sip");
        });
    }

    [AvaloniaFact]
    public async Task ChangingPowerContextDestinationClearsAutomaticConsent()
    {
        await WithWindowAsync(async (window, host) =>
        {
            host.SavePowerContext("default", new(new("http://127.0.0.1:8000", AutoRecall: true, AutoPersist: true)));
            window.Width = 1080;
            window.Height = 730;
            window.Model.Navigate("Workspace");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text && b.IsEffectivelyVisible);
            await UntilAsync(() => Find("Memory") != null);
            Find("Memory")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Edit PowerContext") != null);
            Find("Edit PowerContext")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            await DrawAsync(dialog, "powercontext");
            var toggles = dialog.GetVisualDescendants().OfType<CheckBox>().ToList();
            Assert.Equal(2, toggles.Count);
            Assert.All(toggles, t => Assert.True(t.IsChecked));
            var url = dialog.GetVisualDescendants().OfType<TextBox>()
                .Single(c => AutomationProperties.GetName(c) == "PowerContext server URL");
            url.Text = "http://example.org";
            Assert.All(toggles, t => Assert.False(t.IsChecked));
            var save = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Save connection");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(dialog.IsVisible);
            await DrawAsync(dialog, "powercontext-invalid");
            Assert.True(save.TranslatePoint(default, dialog)!.Value.Y + save.Bounds.Height <= dialog.Bounds.Height);
            Assert.True(host.PowerContext("default")!.Options.AutoRecall);
            url.Text = "https://example.org";
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => host.PowerContext("default")?.Options.BaseUrl == "https://example.org");
            Assert.False(host.PowerContext("default")!.Options.AutoPersist);
            Assert.False(host.PowerContext("default")!.Options.AutoRecall);
            Assert.Empty(window.OwnedWindows);
        });
    }

    [AvaloniaFact]
    public async Task RemoteMemoryResetsConsentWhenTheCredentialOrIsolationChanges()
    {
        await WithWindowAsync(async (window, host) =>
        {
            host.SaveRemoteMemory("default", new(new(RemoteMemory.RemoteMemoryBackend.OpenViking,
                "https://example.org", AutoRecall: true, AutoPersist: true), "OLD_KEY"));
            window.Width = 1080;
            window.Height = 730;
            window.Model.Navigate("Workspace");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text && b.IsEffectivelyVisible);
            await UntilAsync(() => Find("Memory") != null);
            Find("Memory")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Edit OpenViking") != null);
            Find("Edit OpenViking")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            await DrawAsync(dialog, "openviking");
            var toggles = dialog.GetVisualDescendants().OfType<CheckBox>().ToList();
            Assert.Equal(4, toggles.Count);
            var automatic = toggles.Where(t => t.Content?.ToString()?.Contains("automatic") == true).ToArray();
            Assert.Equal(2, automatic.Length);
            Assert.All(automatic, t => Assert.True(t.IsChecked));
            var key = dialog.GetVisualDescendants().OfType<TextBox>()
                .Single(c => AutomationProperties.GetName(c) == "API key environment variable");
            key.Text = "NEW_KEY";
            Assert.All(automatic, t => Assert.False(t.IsChecked));
            foreach (var toggle in automatic) toggle.IsChecked = true;
            toggles.Single(t => t.Content?.ToString()?.StartsWith("Isolate", StringComparison.Ordinal) == true).IsChecked = false;
            Assert.All(automatic, t => Assert.False(t.IsChecked));
            var save = dialog.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Save connection");
            save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => host.RemoteMemory("default")?.KeyVariable == "NEW_KEY");
            Assert.False(host.RemoteMemory("default")!.Options.AutoPersist);
            Assert.False(host.RemoteMemory("default")!.Options.AutoRecall);
            await UntilAsync(() => Find("Use local memory") != null);
            Find("Use local memory")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("Connect ADBPG") != null && Find("Connect OpenViking") != null);
            Assert.Null(host.RemoteMemory("default"));
        }, memoryKey: _ => "synthetic");
    }

    private static T Element<T>(Window window, string name) where T : Control =>
        window.GetVisualDescendants().OfType<T>().Single(c => AutomationProperties.GetAutomationId(c) == name);

    private static async Task UntilAsync(Func<bool> done)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        while (!done()) await Task.Delay(20, limit.Token);
    }

    private static async Task DrawAsync(Window window, string name)
    {
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        window.UpdateLayout();
        using var bitmap = window.CaptureRenderedFrame();
        Assert.NotNull(bitmap);
        if (Environment.GetEnvironmentVariable("QWENPAW_SCREENSHOTS") is { Length: > 0 } directory)
        {
            Directory.CreateDirectory(directory);
            bitmap.Save(Path.Combine(directory, name + ".png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
    }

    [AvaloniaFact]
    public async Task MoveApprovedToolToInboxAndOpenItsOutput()
    {
        var loop = new MockLoop { Call = new("test-id", "check_totals", "{}") };
        await WithWindowAsync(async (window, host) =>
        {
            var token = TestContext.Current.CancellationToken;
            var pending = new TaskCompletionSource<ChatMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var binding = new ToolBinding(new("check_totals", "Verify totals", "{}", true),
                (_, ct) => pending.Task.WaitAsync(ct)) { OffloadTimeout = TimeSpan.FromMinutes(1) };
            window.Model.Navigate("Settings");
            CheckBox? Automatic() => window.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault(box =>
                box.Content?.ToString() == "Move slow tools to the background automatically");
            await UntilAsync(() => Automatic() != null);
            Assert.False(Automatic()!.IsChecked);
            Automatic()!.IsChecked = true;
            Assert.True(host.Offloads.Automatic("default"));
            var chat = host.CreateChat("default");
            var run = host.Runtime.Start(chat.Id, "Verify the totals", options: new() { ScopedTools = [binding] });
            window.Model.SelectChat(chat);
            await UntilAsync(() => window.Model.Approval != null);
            Assert.Null(window.Model.PendingTool);
            window.Model.DecideCommand.Execute("allow");
            await UntilAsync(() => window.Model.MoveTime != null);
            window.Width = 800;
            await DrawAsync(window, "tool-running");
            window.Model.OffloadCommand.Execute("keep");
            await UntilAsync(() => window.Model.MoveTime == null);
            var move = Element<Button>(window, "MoveTool");
            Assert.True(move.IsEffectivelyVisible);
            window.UpdateLayout();
            var point = move.TranslatePoint(new Point(move.Bounds.Width / 2, move.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            await UntilAsync(() => run.Completion.IsCompleted && !window.Model.Busy);
            Assert.Equal(RunState.Completed, (await run.Completion).State);
            Assert.Null(window.Model.PendingTool);
            pending.SetResult(new(Role.Tool, "Confirmed 36 units across the three warehouses."));
            await host.Offloads.WaitAsync(chat.Id, token);
            window.Model.Navigate("Inbox");
            Button? Find(string text) => window.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text);
            await UntilAsync(() => Find("Tasks") != null);
            Find("Tasks")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => Find("View output") != null);
            await DrawAsync(window, "tool-task");
            Find("View output")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var output = Assert.Single(window.OwnedWindows.OfType<Window>());
            await DrawAsync(output, "tool-output");
            Assert.Contains(output.GetVisualDescendants().OfType<SelectableTextBlock>(),
                b => b.Text?.StartsWith("Confirmed 36 units") == true);
            output.Close();
        }, loop);
    }

    [AvaloniaFact]
    public async Task PrivateValueStaysMaskedAndShellSelectionRequiresASeparateAction()
    {
        var key = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        await WithWindowAsync(async (window, host) =>
        {
            var token = TestContext.Current.CancellationToken;
            static Button? Find(Window owner, string text) => owner.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(b => b.Content?.ToString() == text);
            async Task ClickAsync(Window owner, string label)
            {
                await UntilAsync(() => Find(owner, label) is { IsEffectivelyVisible: true, IsEnabled: true });
                Find(owner, label)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            window.Width = 800;
            window.Model.Navigate("Workspace");
            await ClickAsync(window, "Variables");
            await ClickAsync(window, "Add variable");
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var dialog = Assert.Single(window.OwnedWindows.OfType<Window>());
            TextBox Field(string name) => dialog.GetVisualDescendants().OfType<TextBox>()
                .Single(box => AutomationProperties.GetName(box) == name);
            Field("Name").Text = "PATH";
            var secret = Field("Private value");
            Assert.NotEqual('\0', secret.PasswordChar);
            Assert.False(secret.IsUndoEnabled);
            secret.Text = "synthetic-pine-762";
            await ClickAsync(dialog, "Save");
            Assert.True(dialog.IsVisible);
            Field("Name").Text = "TEST_ACCESS";
            await ClickAsync(dialog, "Save");
            await UntilAsync(() => Find(window, "Replace value") != null && secret.Text == "");
            await DrawAsync(window, "variables");
            using var store = host.OpenVariables("default");
            Assert.Equal("synthetic-pine-762", await store.ReadAsync("TEST_ACCESS", token));
            Assert.False(Assert.Single((await store.ListAsync(token)).Variables).AllowShell);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), b => b.Text?.Contains("synthetic-pine-762") == true);
            await ClickAsync(window, "Shell access");
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var selection = Assert.Single(window.OwnedWindows.OfType<Window>());
            var variable = selection.GetVisualDescendants().OfType<CheckBox>().Single(b => b.Content?.ToString() == "TEST_ACCESS");
            variable.IsChecked = true;
            await DrawAsync(selection, "variable-shell");
            await ClickAsync(selection, "Apply");
            await UntilAsync(() => window.GetVisualDescendants().OfType<TextBlock>().Any(b => b.Text == "Available to approved commands"));
            Assert.True(Assert.Single((await store.ListAsync(token)).Variables).AllowShell);
            await ClickAsync(window, "Replace value");
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var edit = Assert.Single(window.OwnedWindows.OfType<Window>());
            var value = edit.GetVisualDescendants().OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "Private value");
            Assert.True(string.IsNullOrEmpty(value.Text));
            await ClickAsync(edit, "Cancel");
        }, variablesKey: () => key);
    }

    private static async Task WithWindowAsync(Func<MainWindow, PawHost, Task> test, IAgentLoop? loop = null,
        Func<string?>? variablesKey = null, Func<string, string?>? memoryKey = null)
    {
        var root = Directory.CreateTempSubdirectory("paw-ui-test-");
        try
        {
            await using var host = new PawHost(root.FullName, loop ?? new MockLoop())
            {
                VariablesKey = variablesKey ?? (() => null),
                MemoryKey = memoryKey ?? (_ => null)
            };
            var window = new MainWindow(host);
            try
            {
                window.Show();
                await test(window, host);
            }
            finally { window.Close(); }
        }
        finally { root.Delete(true); }
    }

    private sealed class MockLoop : IAgentLoop
    {
        public TurnRequest? Last { get; private set; }
        public ToolCall? Call { get; init; }
        public Task<IReadOnlyList<string>> ListModelsAsync(ProviderProfile provider, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<string>>([provider.Model]);

        public async IAsyncEnumerable<TurnEvent> RunAsync(TurnRequest request, ExecuteTool execute,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Last = request;
            if (request.RefreshContext != null) await request.RefreshContext(false, cancellationToken);
            if (Call != null)
            {
                yield return new(TurnEventKind.Message, Message: new(Role.Assistant, "", [Call]));
                yield return new(TurnEventKind.Message, Message: await execute(Call, cancellationToken));
            }
            const string response = "## Ready for review\n\nThe release checklist has three items.\n\n" +
                "- Verify the local model\n- Review the workspace changes\n- Test history recall after restart\n\n" +
                "Use **Scroll** to inspect what was archived.\n⟦ project milestones | release checklist ⟧";
            yield return new(TurnEventKind.Text, response[..19]);
            await Task.Yield();
            yield return new(TurnEventKind.Text, response[19..]);
            yield return new(TurnEventKind.Usage, Usage: new(3100, 63));
            yield return new(TurnEventKind.Message, Message: new(Role.Assistant, response));
        }
    }
}
