using System.Diagnostics;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.OpenUI;
using QwenPaw.Runtime;
using QwenPaw.Scroll;

internal static class InteractiveCheck
{
    internal static async Task<int> RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("paw-interactive-");
        try
        {
            await using var host = new PawHost(temp.FullName);
            var chat = host.CreateChat("default", providerId: "codex");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            var watch = Stopwatch.StartNew();
            var run = host.StartTurn(chat.Id,
                "Return one complete openui-lang fenced block. Copy the application example's structure. " +
                "Use one slider for 1 to 12 guests with step 1 and default 4, one text total of three apples per guest, " +
                "and one Continue button preparing the total number of apples in the draft. No other text.",
                options: new RunOptions(AllowDelegation: false, EnableTools: false, IncludeWorkspace: false)
                { InteractiveAnswers = true });
            using var cancel = timeout.Token.Register(() => host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
            var outcome = await run.Completion;
            var messages = host.Store.History(chat.Id);
            if (outcome.State != RunState.Completed || messages is not [{ Role: Role.User }, { Role: Role.Assistant }])
                throw new InvalidOperationException(outcome.Error ?? "Expected one model answer with no tools.");
            var segments = OpenUiParser.SplitMarkdown(EvictionIndex.VisibleText(messages[^1]));
            var block = segments.Single(segment => segment.IsOpenUi);
            var document = OpenUiParser.Parse(block.Text);
            var slider = Flatten(document.Root).Single(node => node.Kind == OpenUiKind.Slider);
            var button = Flatten(document.Root).Single(node => node.Kind == OpenUiKind.Button);
            var initial = Flatten(document.Root).Any(node => node.Text.Contains("12", StringComparison.Ordinal));
            int guests = Random.Shared.Next(6, 12);
            document.SetNumber(slider.Id, guests);
            var apples = (guests * 3).ToString(System.Globalization.CultureInfo.InvariantCulture);
            bool updated = Flatten(document.Root).Any(node => node.Text.Contains(apples, StringComparison.Ordinal));
            bool draft = document.Activate(button.Id)?.Contains(apples, StringComparison.Ordinal) == true;
            bool unchanged = host.Store.History(chat.Id).Count == 2;
            Console.WriteLine($"Codex returned an interactive block in {watch.Elapsed.TotalSeconds:F2}s. " +
                $"Initial total valid: {initial}. Updated for {guests} guests: {updated}. " +
                $"Draft contains {apples}: {draft}. No follow-up sent: {unchanged}.");
            return slider is { Number: 4, Min: 1, Max: 12, Step: 1 } && initial && updated && draft && unchanged ? 0 : 1;
        }
        finally { temp.Delete(true); }
    }

    private static IEnumerable<OpenUiNode> Flatten(OpenUiNode node)
    {
        yield return node;
        foreach (var child in node.Children)
            foreach (var subnode in Flatten(child)) yield return subnode;
    }
}
