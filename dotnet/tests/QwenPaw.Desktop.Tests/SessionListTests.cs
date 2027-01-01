using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using QwenPaw.Core;
using QwenPaw.Desktop.ViewModels;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    private static CheckBox[] SessionBoxes(Window window) => window.GetVisualDescendants().OfType<CheckBox>()
        .Where(item => item.DataContext is SessionItem && item.IsEffectivelyVisible).ToArray();

    private static Button? SessionAction(Window window, string name, string action) =>
        window.GetVisualDescendants().OfType<Button>().FirstOrDefault(b =>
            b.DataContext is SessionItem row && row.Title == name && AutomationProperties.GetName(b) == action &&
            b.IsEffectivelyVisible && b.IsEffectivelyEnabled);

    [AvaloniaFact]
    public async Task SessionDirectoryFiltersByUserChannelAndNameAndDiscardsOffscreenSelections()
    {
        await WithWindowAsync(async (window, host) =>
        {
            for (int i = 0; i < 27; i++) host.CreateChat("default", $"Design notes {i + 1}");
            var work = ChatSpec.Create("default", "Supplier call notes", "demo", "Caroline", "teams");
            var social = ChatSpec.Create("default", "Ideas", "friends", "Carol", "discord");
            host.Store.SaveChat(work);
            host.Store.SaveChat(social);
            host.SaveAgent(host.CurrentAgent with { Id = "studio", Name = "Studio" });
            host.CreateChat("studio", "Private notes");
            window.UpdateLayout();
            var manage = Element<Button>(window, "Sessions");
            var point = manage.TranslatePoint(new Point(manage.Bounds.Width / 2, manage.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.Equal("Sessions", window.Model.Page);
            await UntilAsync(() => SessionBoxes(window).Length == 25);
            var all = Element<CheckBox>(window, "SessionSelectPage");
            all.IsChecked = true;
            all.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => SessionBoxes(window).All(box => box.IsChecked == true));
            var delete = Element<Button>(window, "SessionBatchDelete");
            Assert.Equal("Delete (25)", delete.Content);
            Press(Element<Button>(window, "SessionNext"));
            await UntilAsync(() => SessionBoxes(window).Length == 4);
            Assert.False(delete.IsEnabled);
            Assert.All(SessionBoxes(window), box => Assert.False(box.IsChecked));
            Press(Element<Button>(window, "SessionPrevious"));
            await UntilAsync(() => SessionBoxes(window).Length == 25);
            var user = Element<TextBox>(window, "SessionUser");
            user.Text = "No such user";
            user.Text = "CaROL";
            await UntilAsync(() => SessionBoxes(window).Length == 2);
            var channel = Element<ComboBox>(window, "SessionChannel");
            channel.SelectedItem = "teams";
            await UntilAsync(() => SessionBoxes(window).Length == 1);
            Assert.Equal(work.Id, ((SessionItem)SessionBoxes(window)[0].DataContext!).Snapshot.Chat.Id);
            channel.SelectedIndex = 0;
            user.Text = "";
            var name = Element<TextBox>(window, "SessionName");
            name.Text = "Call";
            await UntilAsync(() => SessionBoxes(window).Length == 1 && SessionAction(window, work.Name, work.Name) != null);
            name.Text = "";
            await UntilAsync(() => SessionBoxes(window).Length == 25);
            await DrawAsync(window, "sessions");
            window.Width = 680;
            await DrawAsync(window, "sessions-narrow");
            Assert.True(Element<Button>(window, "SessionBatchDelete").IsEffectivelyVisible);
            Press(SessionAction(window, work.Name, work.Name)!);
            Assert.Equal(work.Id, window.Model.Chat!.Id);
            Assert.Equal("Chat", window.Model.Page);
            Assert.Single(host.Store.Chats("studio"));
        });
    }

    [AvaloniaFact]
    public async Task SessionRenameAndArchiveKeepTheOwnersDraftAndFollowTheSelectedTab()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var chat = host.CreateChat("default", "A first sketch");
            window.Model.SelectChat(chat);
            window.Model.Draft = "Try warm colors";
            window.Model.Navigate("Sessions");
            await UntilAsync(() => SessionAction(window, chat.Name, "Rename chat") != null);
            Press(SessionAction(window, chat.Name, "Rename chat")!);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var edit = Assert.Single(window.OwnedWindows.OfType<Window>());
            edit.GetVisualDescendants().OfType<TextBox>().Single().Text = "Sketch options";
            Press(Named(edit, "Save")!);
            await UntilAsync(() => SessionAction(window, "Sketch options", "Archive chat") != null);
            Assert.Equal("Sketch options", window.Model.Chat!.Name);
            Press(SessionAction(window, "Sketch options", "Archive chat")!);
            await UntilAsync(() => window.Model.Archived && SessionBoxes(window).Length == 0);
            Press(Element<Button>(window, "SessionArchived"));
            await UntilAsync(() => SessionAction(window, "Sketch options", "Restore chat") != null);
            Press(SessionAction(window, "Sketch options", "Restore chat")!);
            await UntilAsync(() => !window.Model.Archived && SessionBoxes(window).Length == 0);
            Assert.Equal("Try warm colors", window.Model.Draft);
            Assert.Equal("Sessions", window.Model.Page);
        });
    }

    [AvaloniaFact]
    public async Task ReviewedSessionDeletionSkipsChangedRowsAndClearsOnlyDeletedDrafts()
    {
        await WithWindowAsync(async (window, host) =>
        {
            var first = host.CreateChat("default", "Travel wishlist");
            var second = host.CreateChat("default", "Sketchbook");
            var keep = host.CreateChat("default", "Reading list");
            host.Store.Append(first.Id, new(Role.User, "Private text"));
            window.Model.Draft = "Other work";
            window.Model.SelectChat(second);
            window.Model.Draft = "A sketch";
            window.Model.SelectChat(first);
            window.Model.Draft = "Check schedules";
            window.Model.Navigate("Sessions");
            await UntilAsync(() => SessionBoxes(window).Length == 3);
            foreach (var box in SessionBoxes(window))
                box.IsChecked = ((SessionItem)box.DataContext!).Snapshot.Chat.Id != keep.Id;
            var delete = Element<Button>(window, "SessionBatchDelete");
            await UntilAsync(() => Equals(delete.Content, "Delete (2)"));
            Press(delete);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            var confirm = Assert.Single(window.OwnedWindows.OfType<Window>());
            var text = confirm.GetVisualDescendants().OfType<SelectableTextBlock>().Single().Text;
            Assert.Contains(first.Name, text);
            Assert.Contains(second.Name, text);
            Assert.DoesNotContain(keep.Name, text);
            Assert.DoesNotContain("Private text", text);
            Assert.Contains("Scroll history", text);
            await DrawAsync(confirm, "sessions-confirm");
            Press(Named(confirm, "Cancel")!);
            Assert.Equal(3, host.Store.Chats("default").Count);
            Press(delete);
            await UntilAsync(() => window.OwnedWindows.Count > 0);
            confirm = Assert.Single(window.OwnedWindows.OfType<Window>());
            host.Store.Append(second.Id, new(Role.User, "Another process made a change"));
            Press(Named(confirm, "Delete")!);
            await UntilAsync(() => SessionBoxes(window).Length == 2 && delete.IsEffectivelyVisible);
            Assert.Null(host.Store.GetChat(first.Id));
            Assert.NotNull(host.Store.GetChat(second.Id));
            Assert.NotNull(host.Store.GetChat(keep.Id));
            Assert.Equal("Sessions", window.Model.Page);
            Assert.Contains("Skipped · 1", window.Model.Notice);
            Assert.Null(window.Model.Chat);
            Assert.Empty(window.Model.Messages);
            Assert.Equal("Other work", window.Model.Draft);
            window.Model.SelectChat(second);
            Assert.Equal("A sketch", window.Model.Draft);
        });
    }
}
