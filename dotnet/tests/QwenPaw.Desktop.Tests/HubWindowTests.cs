using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using QwenPaw.Hub;
using QwenPaw.HubClient;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task TeamHubSignsInAndStreamsASeparateConversationOverLoopback()
    {
        var token = TestContext.Current.CancellationToken;
        var loop = new MockLoop();
        var root = Directory.CreateTempSubdirectory("paw-ui-hub-");
        try
        {
            await using var hub = new PawHub(root.FullName, LocalHubRuntime.LaunchAsync);
            var password = Guid.NewGuid().ToString("N") + "!a1A";
            hub.Accounts.InitializeAdmin("operator", password);
            hub.Accounts.CreateUser("member", password);
            await using var service = hub.Build(0);
            await service.StartAsync(token);
            try
            {
                var port = new Uri(Assert.Single(service.Urls)).Port;
                await WithWindowAsync(async (window, host) =>
                {
                    window.Model.Navigate("Connections");
                    await UntilAsync(() => Named(window, "Team Hub") != null);
                    Press(Named(window, "Team Hub")!);
                    await UntilAsync(() => Named(window, "Open Team Hub") != null);
                    Press(Named(window, "Open Team Hub")!);
                    await UntilAsync(() => window.OwnedWindows.Count > 0);
                    var member = Assert.Single(window.OwnedWindows.OfType<HubWindow>());
                    try
                    {
                        Element<TextBox>(member, "HubPort").Text = port.ToString(CultureInfo.InvariantCulture);
                        Element<TextBox>(member, "HubUsername").Text = "member";
                        Element<TextBox>(member, "HubPassword").Text = password;
                        Press(Element<Button>(member, "HubEnter"));
                        await UntilAsync(() => Named(member, "Sign out") != null);
                        Assert.True(string.IsNullOrEmpty(Element<TextBox>(member, "HubPassword").Text));
                        Assert.False(Element<Button>(member, "HubInvitations").IsEffectivelyVisible);
                        Press(Element<Button>(member, "HubChat"));
                        await UntilAsync(() => member.GetVisualDescendants().OfType<TextBox>()
                            .Any(t => AutomationProperties.GetAutomationId(t) == "HubComposer" && t.IsEffectivelyEnabled));
                        Element<TextBox>(member, "HubComposer").Text = "Is the Hub online?";
                        await UntilAsync(() => Element<Button>(member, "HubSend").IsEffectivelyEnabled);
                        Press(Element<Button>(member, "HubSend"));
                        await UntilAsync(() => member.GetVisualDescendants().OfType<SelectableTextBlock>()
                            .Any(t => t.Text?.Contains("Hub is online.", StringComparison.Ordinal) == true));
                        await DrawAsync(member, "team-hub");
                        Press(Element<Button>(member, "HubSignOut"));
                        await UntilAsync(() => Named(member, "Sign in") != null);
                        Assert.DoesNotContain(member.GetVisualDescendants().OfType<SelectableTextBlock>(),
                            t => t.Text == "Is the Hub online?");
                    }
                    finally { member.Close(); }
                    Assert.Empty(host.Store.Chats("default"));
                    Assert.Null(loop.Last);
                }, loop);
            }
            finally { await service.StopAsync(CancellationToken.None); }
        }
        finally { root.Delete(true); }
    }
}
