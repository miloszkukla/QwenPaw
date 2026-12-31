using Microsoft.AspNetCore.Routing;
using QwenPaw.Core;
using QwenPaw.Loops;
using QwenPaw.Runtime;

namespace QwenPaw.ManagementApi;

public sealed partial class DesktopApi
{
    private void Workflows(RouteGroupBuilder group)
    {
        const string loops = "/chats/{chatId}/loops";
        Map(group, "GET", loops, call =>
        {
            var chat = LoopChat(call);
            var mode = call.Query("mode") is { } value ? Mode(value) : (LoopMode?)null;
            return _host.Loops.List(chat.Id).Where(s => mode == null || s.Mode == mode).Select(Progress).ToArray();
        });
        Map(group, "GET", loops + "/{loopId}", call => Progress(Loop(call, LoopChat(call))));
        Map(group, "POST", loops, StartLoop);
        Map(group, "POST", loops + "/{loopId}/{action}", ControlLoop);
    }

    private ChatSpec LoopChat(Call call) => Chat(call, call.Route("chatId"), importedMission: true);

    private LoopSession Loop(Call call, ChatSpec chat) =>
        _host.Loops.Status(chat.Id, call.Route("loopId")) ?? throw new KeyNotFoundException();

    private static LoopMode Mode(string mode) => mode switch
    {
        "goal" => LoopMode.Goal,
        "mission" => LoopMode.Mission,
        _ => throw new Rejected(400, "Choose goal or mission.")
    };

    private static object Progress(LoopSession session) => new
    {
        session.Id,
        session.ChatId,
        session.AgentId,
        session.Mode,
        session.Phase,
        session.Revision,
        objective = Display(session.Objective),
        session.CreatedAt,
        session.UpdatedAt,
        session.Iterations,
        session.TokensUsed,
        session.ToolCalls,
        session.Budget,
        session.Remaining,
        session.PendingVerification,
        session.LastVerdict,
        session.PassedStories,
        session.CurrentStoryId,
        verification_instructions = session.VerificationInstructions == null ? null : Display(session.VerificationInstructions),
        stories = session.Stories.Select(item => new
        {
            item.Story.Id,
            title = Display(item.Story.Title),
            description = item.Story.Description == null ? null : Display(item.Story.Description),
            acceptance_criteria = item.Story.AcceptanceCriteria.Select(Display),
            item.Story.DependsOn,
            item.Story.Priority,
            item.Attempts,
            item.Passed
        }),
        session.IsTerminal
    };

    private static LoopCommand Budget(LoopCommand command, Payload body)
    {
        command = command with
        {
            MaxIterations = body.Number("max_iterations"),
            MaxToolCalls = body.Number("max_tool_calls"),
            MaxTokens = body.Long("max_tokens"),
            MaxRetriesPerStory = body.Number("max_retries_per_story"),
            TimeoutSeconds = body.Number("timeout_seconds")
        };
        if (command.MaxIterations is < 1 or > 500 || command.MaxTokens is < 1 ||
            command.MaxToolCalls is < 1 || command.TimeoutSeconds is < 1 or > 4_294_967 ||
            command.MaxRetriesPerStory is < 0 or > 10 ||
            command.Mode == LoopMode.Mission && command.MaxIterations is > 100 ||
            command.Mode == LoopMode.Goal && command.MaxRetriesPerStory != null)
            throw new Rejected(400, "Invalid loop budget.");
        return command;
    }

    private object StartLoop(Call call)
    {
        var chat = LoopChat(call);
        var body = call.Body;
        body.Only("mode", "objective", "verification_instructions", "max_iterations", "max_tool_calls", "max_tokens",
            "max_retries_per_story", "timeout_seconds", "confirm");
        call.Confirm();
        var mode = Mode(body.Need("mode"));
        var objective = body.Need("objective", 32000);
        var instructions = body.Text("verification_instructions", 4000);
        if (Protected(objective) || instructions != null && (mode != LoopMode.Mission || Protected(instructions)))
            throw new Rejected(400, "Check the objective and mission verification instructions.");
        if (_host.Loops.List(chat.Id).Any(s => s.Phase is LoopPhase.Planning or LoopPhase.AwaitingConfirmation or
            LoopPhase.Ready or LoopPhase.Working or LoopPhase.Verifying))
            throw new Rejected(409, "This chat has an active loop.");
        var command = Budget(new LoopCommand(mode, LoopAction.Start, objective, VerificationInstructions: instructions), body);
        return Start(chat, command, $"/{mode.ToString().ToLowerInvariant()} {objective}");
    }

    private object ControlLoop(Call call)
    {
        var chat = LoopChat(call);
        var session = Loop(call, chat);
        var action = call.Route("action") switch
        {
            "confirm" => LoopAction.Confirm,
            "run" => LoopAction.Run,
            "pause" => LoopAction.Pause,
            "resume" => LoopAction.Resume,
            "cancel" => LoopAction.Cancel,
            _ => throw new KeyNotFoundException()
        };
        if (action == LoopAction.Resume)
            call.Body.Only("confirm", "revision", "max_iterations", "max_tool_calls", "max_tokens",
                "max_retries_per_story", "timeout_seconds");
        else call.Body.Only("confirm", "revision");
        call.Confirm();
        var revision = call.Body.Long("revision");
        if (action == LoopAction.Confirm && revision == null)
            throw new Rejected(400, "Review the mission and supply its exact revision.");
        if (revision != null && revision != session.Revision)
            throw new Rejected(409, "Review the current loop revision.");
        if (action == LoopAction.Pause) return Progress(_host.Loops.Pause(chat.Id, session.Id));
        if (action == LoopAction.Cancel) return Progress(_host.Loops.Cancel(chat.Id, session.Id));
        if (action == LoopAction.Confirm && (session.Mode != LoopMode.Mission || session.Phase != LoopPhase.AwaitingConfirmation) ||
            action == LoopAction.Run && session.Phase != LoopPhase.Ready ||
            action == LoopAction.Resume && session.Phase is not (LoopPhase.Paused or LoopPhase.Blocked or LoopPhase.BudgetExhausted))
            throw new Rejected(409, "This action is unavailable in the current loop phase.");
        var command = Budget(new LoopCommand(session.Mode, action, LoopId: session.Id, Revision: revision), call.Body);
        return Start(chat, command, $"/{session.Mode.ToString().ToLowerInvariant()} {call.Route("action")} {session.Id}");
    }

    private object Start(ChatSpec chat, LoopCommand command, string input)
    {
        if (chat.Archived) throw new InvalidOperationException();
        var run = _host.StartLoop(chat.Id, input, command, new RunOptions(Interactive: true));
        return new { chat_id = chat.Id, run_id = run.Snapshot.Info.Id, status = run.Snapshot.Info.State };
    }
}
