using Avalonia.Controls;
using Avalonia.Headless.XUnit;

namespace QwenPaw.Desktop.Tests;

public sealed partial class WindowTests
{
    [AvaloniaFact]
    public async Task SharedSkillStartsInThePoolAndReachesOnlyTheReviewedAgentDisabled()
    {
        await WithWindowAsync(async (window, host) =>
        {
            host.SaveAgent(host.CurrentAgent with { Id = "spare", Name = "Spare" }, create: true);
            window.Model.Navigate("Skills");
            await UntilAsync(() => Named(window, "Shared pool") != null);
            Press(Named(window, "Shared pool")!);
            await UntilAsync(() => Named(window, "New pool skill") != null);
            Press(Named(window, "New pool skill")!);
            var editor = await Dialog("Create shared skill");
            Element<TextBox>(editor, "PoolMarkdown").Text =
                "---\nname: invoices\ndescription: Check rows\nversion: 1.0.0\n---\nReview the invoice.\n";
            Press(Named(editor, "Review changes")!);
            var review = await Dialog("Review shared skill");
            Assert.Empty(host.SharedSkills.List());
            Press(Named(review, "Save to pool")!);
            await UntilAsync(() => Named(window, "Distribute") != null);
            Assert.Equal("invoices", Assert.Single(host.SharedSkills.List()).Name);
            await DrawAsync(window, "shared-skills");
            Press(Named(window, "Distribute")!);
            var picker = await Dialog("Distribute invoices");
            Assert.False(Element<CheckBox>(picker, "PoolTarget-default").IsChecked);
            var spare = Element<CheckBox>(picker, "PoolTarget-spare");
            Assert.False(spare.IsChecked);
            spare.IsChecked = true;
            Press(Named(picker, "Review distribution")!);
            var selection = await Dialog("Review distribution");
            Assert.DoesNotContain(host.Workspace("spare").ListSkills(), s => s.Name == "invoices");
            Press(Named(selection, "Apply to selected agents")!);
            var results = await Dialog("Distribution results");
            Press(Named(results, "Close")!);
            await UntilAsync(() => window.OwnedWindows.Count == 0);
            Assert.False(Assert.Single(host.Workspace("spare").ListSkills(), s => s.Name == "invoices").Enabled);
            Assert.DoesNotContain(host.Workspace("default").ListSkills(), s => s.Name == "invoices");

            async Task<Window> Dialog(string title)
            {
                await UntilAsync(() => window.OwnedWindows.OfType<Window>().Any(w => w.Title == title));
                return Assert.Single(window.OwnedWindows.OfType<Window>(), w => w.Title == title);
            }
        });
    }
}
