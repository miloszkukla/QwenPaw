using System.Globalization;
using QwenPaw.Storage;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private async Task ReceiptsAsync(List<string> args)
    {
        if (args is ["list", ..])
        {
            var channel = Option(args, "--channel");
            bool unresolved = Flag(args, "--unresolved");
            var limit = int.Parse(Option(args, "--limit") ?? "100", NumberStyles.None, CultureInfo.InvariantCulture);
            var offset = int.Parse(Option(args, "--offset") ?? "0", NumberStyles.None, CultureInfo.InvariantCulture);
            if (args.Count != 1) throw new ArgumentException("See receipts list in qwenpaw help.");
            Json(host.DeliveryReceipts(agentId, channel, unresolved, limit, offset).Select(receipt => new
            {
                receipt.Id, receipt.Channel, receipt.State, receipt.ClaimedAt, receipt.FinishedAt,
                receipt.AcknowledgementCount, receipt.NeedsReview, receipt.ResolvedAt
            }));
        }
        else if (args is ["show", var id])
            Json(host.GetDeliveryReceipt(agentId, id) ?? throw new KeyNotFoundException("Receipt not found."));
        else if (args is ["resolve", var handle, "--confirm"])
        {
            if (host.GetDeliveryReceipt(agentId, handle)?.NeedsReview != true)
                throw new InvalidOperationException("Choose a receipt that needs review.");
            if (!Console.IsInputRedirected)
                Console.Error.WriteLine("Describe what you verified in the channel. This records a note without resending.");
            var note = new char[DeliveryReceipt.MaxNoteLength + 1];
            int length = 0;
            while (length < note.Length)
            {
                int count = await Console.In.ReadAsync(note.AsMemory(length, 1), token);
                if (count == 0 || note[length] is '\n' or '\r') break;
                length++;
            }
            Json(host.ResolveDeliveryReceipt(agentId, handle, new string(note, 0, length)));
        }
        else throw new ArgumentException("Use receipts list, show <id> or resolve <id> --confirm.");
    }
}
