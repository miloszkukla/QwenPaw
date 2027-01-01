using QwenPaw.AgentImport;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private void ImportAgentAssets(string[] args)
    {
        var importer = new AgentImporter(Store);
        var owner = Agent.Id;
        if (args is ["drafts"])
        {
            Json(importer.Drafts(owner));
            return;
        }
        if (args is ["discard", var key, "--confirm"])
        {
            if (!importer.DiscardDraft(owner, key)) throw new KeyNotFoundException("Draft not found.");
            Print("Discarded the imported draft.");
            return;
        }
        if (args is not ["codex" or "qoder", var root, .. var flags])
            throw new ArgumentException("Choose import codex <folder>, import qoder <folder> or import drafts.");
        var options = flags.ToList();
        var provider = args[0] == "codex" ? ImportProvider.Codex : ImportProvider.Qoder;
        var source = new AgentSource(provider, root, Option(options, "--user-data"));
        var fingerprint = Option(options, "--apply");
        var selected = new List<string>();
        while (Option(options, "--item") is { } item) selected.Add(item);
        if (options.Count != 0 || fingerprint == null && selected.Count > 0)
            throw new ArgumentException("Preview a folder first. Supply --apply <fingerprint> and one --item <key> per selection.");
        if (fingerprint == null)
        {
            Json(importer.Preview(source, owner, token));
            return;
        }
        Json(importer.Apply(source, owner, fingerprint, selected, token));
    }
}
