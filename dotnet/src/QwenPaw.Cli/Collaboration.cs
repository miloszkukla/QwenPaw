using QwenPaw.Core;
using QwenPaw.Creator;
using QwenPaw.Inbox;
using QwenPaw.Teams;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private ChatSpec OwnedChat(string chatId)
    {
        var chat = host.Chat(chatId);
        return chat.AgentId == Agent.Id ? chat : throw new ArgumentException("Choose the chat's owning agent.");
    }

    private async Task TeamAsync(List<string> args)
    {
        if (args is ["tools", var enabled])
        {
            host.SetTeamTools(Agent.Id, On(enabled));
            return;
        }
        if (args.Count < 2) throw new ArgumentException("Choose a caller chat and team operation.");
        var caller = OwnedChat(args[0]);
        string[]? Names(string flag) => Option(args, flag)?.Split(',',
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        void Output(TeamReply reply)
        {
            Json(reply);
            if (reply.Task.State is TaskState.Cancelled or TaskState.Failed or TaskState.TimedOut)
                throw new InvalidOperationException(reply.Task.Error ?? reply.Task.State.ToString());
        }
        var team = host.Teams;
        var requestId = Option(args, "--request-id");
        var session = Option(args, "--session");
        var tools = Names("--tools");
        var skills = Names("--skills");
        bool fork = Flag(args, "--fork");
        switch (args)
        {
            case [_, "agents"]: Json(team.Agents(caller.Id)); return;
            case [_, "list"]: Json(team.List(caller.Id)); return;
            case [_, "progress", var id]: Json(team.Progress(caller.Id, id)); return;
            case [_, "result", var id]: Output(team.Retrieve(caller.Id, id)); return;
            case [_, "cancel", var id]: Json(await team.CancelAsync(caller.Id, id, cancellationToken: token)); return;
            case [_, "ask", var id, .. var words] when words.Count > 0 && !fork && tools == null && skills == null:
                Output(await team.ChatAsync(caller.Id, new(id, string.Join(' ', words), session,
                    ClientRequestId: requestId), token));
                return;
            case [_, "spawn", .. var words] when words.Count > 0 && session == null:
                Output(await team.RunSubagentAsync(caller.Id, new(string.Join(' ', words), fork,
                    AllowedTools: tools, Skills: skills, ClientRequestId: requestId), token));
                return;
            default: throw new ArgumentException("See qwenpaw help for team operations.");
        }
    }

    private async Task CreatorAsync(List<string> args)
    {
        var ffmpeg = Option(args, "--ffmpeg");
        if (args is ["generate", .. var creation])
        {
            await GenerateAsync(creation, ffmpeg);
            return;
        }
        var creator = host.Creator(Agent.Id, ffmpeg == null ? null : Path.GetFullPath(ffmpeg));
        switch (args)
        {
            case [] or ["list"]: Json(await creator.ListAsync(token)); return;
            case ["new", var name, .. var goal] when goal.Count > 0:
                Json(await creator.CreateAsync(name, string.Join(' ', goal), cancellationToken: token));
                return;
            case ["show", var id]: Json(await creator.GetAsync(id, token)); return;
            case ["import", var id, var path]: Json(await creator.ImportAssetAsync(id, path, token)); return;
            case ["select", var id, .. var assets]: Json(await creator.SelectAsync(id, assets, token)); return;
            case ["link", var chat, var id]: await host.LinkCreatorAsync(OwnedChat(chat).Id, id, token); return;
            case ["unlink", var chat]: await host.LinkCreatorAsync(OwnedChat(chat).Id, null, token); return;
            case ["review", var id, var proposal]: Json(await creator.GetReviewAsync(id, proposal, token)); return;
            case ["keep" or "reject", var id, var proposal]:
                Json(await creator.ReviewAsync(id, proposal, args[0] == "keep", token));
                return;
            case ["restore", var id, var version]:
                Json(await creator.RollbackAsync(id, int.Parse(version), token));
                return;
            case ["export", var id, var kind, var path]:
                var result = await creator.ExportAsync(id, Enum.Parse<CreatorExportFormat>(kind, true), token);
                await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await stream.WriteAsync(result.Data, token);
                Json(new { result.Version, result.MediaType, bytes = result.Data.Length, file = Path.GetFullPath(path) });
                return;
            default: throw new ArgumentException("See qwenpaw help for Creator operations.");
        }
    }
}
