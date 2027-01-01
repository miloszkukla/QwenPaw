using System.Globalization;
using QwenPaw.Core;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task CloudPlansAsync(ChatSpec chat, string[] args)
    {
        var service = host.CloudPlans;
        var id = chat.Id;
        if (args is ["on" or "off"])
        {
            host.EnableCloudPlanTools(id, args[0] == "on");
            Print($"Plan tools {args[0]} for chat {id}.");
            return;
        }
        if (args is ["history"])
        {
            Json(service.History(id).Select(row => new
            {
                row.Revision, row.UpdatedAt, row.Operation, row.Total, row.Passed, row.IsReviewed
            }));
            return;
        }
        if (args is [] or ["show"])
        {
            Json(new { chatId = id, tools = host.CloudPlanToolsEnabled(id), plan = service.Load(id) });
            return;
        }
        if (args.Length < 2 || !long.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var revision))
            throw new ArgumentException("Supply the plan revision shown by cloud plans <chat-id> show.");
        if (args is ["show", _])
        {
            Json(service.Load(id, revision));
            return;
        }

        string ComparisonId()
        {
            var current = service.Load(id);
            if (current.Revision != revision) throw new InvalidOperationException("Reload the plan and review its current revision.");
            return current.Comparison?.Id ?? throw new InvalidOperationException("There is no comparison in this chat.");
        }
        async Task<string> Input(string path)
        {
            const int limit = 192 * 1024;
            await using var file = File.OpenRead(path);
            if (file.Length > limit) throw new InvalidDataException("A plan file may contain at most 192 KiB.");
            var bytes = new byte[checked((int)file.Length)];
            await file.ReadExactlyAsync(bytes, token);
            return new System.Text.UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF');
        }

        var result = args switch
        {
            ["compare", _, var path, .. var names] when names.Length <= 1 =>
                service.Compare(id, revision, await Input(path), names.Length == 0 ? null : await Input(names[0]), token),
            ["edit", _, var path] => service.ManagePrd(id, revision, await Input(path), token),
            ["choose", _, var number, .. var notes] when notes.Length <= 1 =>
                service.Choose(id, revision, ComparisonId(), int.Parse(number, NumberStyles.None, CultureInfo.InvariantCulture),
                    notes.FirstOrDefault(), token),
            ["feedback", _, var text] => service.RequestChanges(id, revision, ComparisonId(), text, token),
            ["decline", _, .. var notes] when notes.Length <= 1 =>
                service.Decline(id, revision, ComparisonId(), notes.FirstOrDefault(), token),
            ["review", _, .. var notes] when notes.Length <= 1 => service.Review(id, revision, notes.FirstOrDefault(), token),
            ["passed", _, .. var stories] when stories.Length > 0 => service.MarkPassed(id, revision, stories, token),
            _ => throw new ArgumentException("Unknown plan command. See qwenpaw --help.")
        };
        Json(result);
    }
}
