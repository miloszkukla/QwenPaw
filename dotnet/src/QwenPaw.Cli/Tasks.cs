using QwenPaw.Core;
using QwenPaw.Inbox;
using QwenPaw.Web;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private void Web(string[] args)
    {
        var current = host.WebOptions(Agent.Id);
        var options = args switch
        {
            [] => current,
            ["search", var enabled, .. var names] when names.Length <= 1 => current with
            {
                SearchEnabled = On(enabled),
                Provider = names.Length == 0 ? current.Provider : Enum.Parse<SearchProvider>(names[0], true),
                PrivateSearchKey = current.PrivateSearchKey &&
                    (names.Length == 0 || current.Provider.ToString().Equals(names[0], StringComparison.OrdinalIgnoreCase))
            },
            ["fetch", var enabled] => current with { FetchEnabled = On(enabled) },
            ["key", "profile"] => current with { PrivateSearchKey = true },
            ["key", "environment"] => current with { PrivateSearchKey = false },
            _ => throw new ArgumentException("Choose web search or fetch with on or off, or web key profile|environment.")
        };
        if (args.Length != 0) host.SaveWebOptions(Agent.Id, options);
        Json(options);
    }

    private void Inbox(string[] args)
    {
        var inbox = host.Inbox;
        switch (args)
        {
            case [] or ["list"] or ["list", "unread"]:
                Json(inbox.Query(Agent.Id, args.Length > 1));
                return;
            case ["read", var id]:
                Json(inbox.MarkRead(Agent.Id, [id]));
                return;
            case ["clear-unread"]:
                Json(inbox.MarkAllRead(Agent.Id));
                return;
            case ["trace", var id]:
                Json(inbox.GetTrace(Agent.Id, id));
                return;
            case ["notifications"]:
                Json(inbox.Notifications(Agent.Id));
                return;
            default: throw new ArgumentException("See qwenpaw help for inbox commands.");
        }
    }

    private async Task TasksAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"]:
                Json(host.Inbox.Tasks(Agent.Id));
                return;
            case ["show", var id]:
                Json(host.Inbox.GetTask(Agent.Id, id) ?? throw new ArgumentException("Unknown task."));
                return;
            case ["offload"]:
                Json(new { automatic = host.Offloads.Automatic(Agent.Id) });
                return;
            case ["offload", var enabled]:
                host.Offloads.SetAutomatic(Agent.Id, On(enabled));
                Json(new { automatic = host.Offloads.Automatic(Agent.Id) });
                return;
            case ["output", var taskId]:
                var tool = host.Inbox.GetTask(Agent.Id, taskId) ?? throw new ArgumentException("Unknown task.");
                if (!ToolOffloads.IsTool(tool)) throw new ArgumentException("Select a background tool task.");
                Print(host.Offloads.ReadResult(OwnedChat(tool.TargetChatId), taskId));
                return;
            case ["cancel", var taskId]:
                var task = host.Inbox.GetTask(Agent.Id, taskId) ?? throw new ArgumentException("Unknown task.");
                Json(await host.Tasks.CancelAsync(Agent.Id, task.CallerSessionId, taskId, cancellationToken: token));
                return;
            case ["run", var callerId, var targetAgent, .. var words] when words.Length > 0:
                var caller = host.Chat(callerId);
                if (caller.AgentId != Agent.Id) throw new ArgumentException("Use the caller's agent.");
                var prompt = string.Join(" ", words);
                var target = ChatSpec.Create(host.Agent(targetAgent).Id, source: "task") with { GroupId = "tasks" };
                Store.SaveChat(target);
                var job = host.Tasks.Submit(callerId, target.Id, prompt, notifyUser: true);
                Console.Error.WriteLine("Task " + job.TaskId);
                while (job.State == TaskState.Running)
                {
                    var current = await host.Inbox.WaitAsync(Agent.Id, caller.SessionId, [job.TaskId],
                        cancellationToken: token);
                    job = current.Tasks.Single();
                }
                Json(job);
                if (job.State != TaskState.Completed) throw new InvalidOperationException(job.Error ?? job.State.ToString());
                return;
            default: throw new ArgumentException("See qwenpaw help for task commands.");
        }
    }
}
