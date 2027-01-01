using System.Globalization;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.Loops;
using QwenPaw.Runtime;
using QwenPaw.Scroll;
using QwenPaw.Visual;

namespace QwenPaw.Cli;

public sealed partial class Program
{
    private void ConfigureLoop(string[] args)
    {
        var current = LoopOptions.Load(Store, agentId);
        var next = args switch
        {
            [] or ["show"] => current,
            ["repetition", "on" or "off"] => current with { Repetition = args[1] == "on" },
            ["batches", "on" or "off"] => current with { ToolBatches = args[1] == "on" },
            ["create-goal", "on" or "off"] => current with { CreateGoal = args[1] == "on" },
            ["rubric", "on" or "off"] => current with { CompletionCheck = args[1] == "on" },
            ["rubric", "on", var count] => current with { CompletionCheck = true, Reminders = int.Parse(count, CultureInfo.InvariantCulture) },
            ["prompt", .. var text] => current with { Prompt = string.Join(' ', text) },
            _ => throw new ArgumentException("Use loop show, repetition, batches, create-goal, rubric or prompt.")
        };
        if (current != next) next.Save(Store, agentId);
        Json(next);
    }

    private async Task ChatAsync(List<string> args)
    {
        if (Flag(args, "--list-tools"))
        {
            if (args.Count > 0) throw new ArgumentException("Use chat --list-tools on its own.");
            Json(host.SelectableTools(Agent.Id).Select(t => new
            {
                t.Name, t.Description, t.RequiresApproval, EstimatedTokens = ToolSelection.Estimate(t)
            }));
            return;
        }
        var id = Option(args, "--chat");
        var provider = Option(args, "--provider");
        var projectPath = Option(args, "--project");
        if (projectPath != null)
        {
            if (args.TakeWhile(x => x != "--").Any(x => x.StartsWith("--", StringComparison.Ordinal) &&
                x is not ("--attach" or "--native-pdf")))
                throw new ArgumentException("Use --project without other tools or task modes. Put literal options after --.");
            if (Console.IsInputRedirected || Console.IsErrorRedirected)
                throw new ArgumentException("Use --project in an interactive terminal to review each operation.");
        }
        var selectedTools = new List<string>();
        while (Option(args, "--tool") is { } tool) selectedTools.Add(tool);
        if (selectedTools.Count > 0)
        {
            if (args.TakeWhile(x => x != "--").Any(x => x is "--no-tools" or "--scroll-only" or "--skill-only" or
                "--visual" or "--openui" or "--chrome-tab" or "--browser-origin" or "--browser-executable" or
                "--show-browser" or "--trust-mcp" or "--trust-acp" or "--trust-cloud"))
                throw new ArgumentException("Use --tool without another tool, browser or task mode.");
            ToolSelection.Check(host.SelectableTools(Agent.Id, !Console.IsInputRedirected), selectedTools);
        }
        bool plain = Flag(args, "--no-tools");
        bool recall = Flag(args, "--scroll-only");
        bool interactiveAnswers = Flag(args, "--openui");
        bool skill = Flag(args, "--skill-only");
        var visual = Option(args, "--visual");
        if (skill && (plain || recall || visual != null || interactiveAnswers))
            throw new ArgumentException("Use --skill-only on its own with a direct skill command.");
        if (visual != null && (plain || recall)) throw new ArgumentException("Visual Compact needs full Scroll access.");
        if (plain && recall) throw new ArgumentException("Choose either --no-tools or --scroll-only.");
        var executable = Option(args, "--browser-executable");
        var chrome = Option(args, "--chrome-tab");
        if (chrome != null && (plain || recall || skill || Console.IsInputRedirected || Console.IsErrorRedirected ||
            !Agent.ToolsEnabled || Agent.DisabledTools?.Contains("chrome_tab") == true))
            throw new ArgumentException("Sharing a Chrome tab needs tools and a private interactive terminal.");
        bool visible = Flag(args, "--show-browser");
        var origins = new List<string>();
        while (Option(args, "--browser-origin") is { } origin) origins.Add(origin);
        if ((executable != null || visible) && origins.Count == 0)
            throw new ArgumentException("Supply at least one --browser-origin for browser access.");
        if (origins.Count != 0 && (plain || recall || skill || Console.IsInputRedirected))
            throw new ArgumentException("Browser access needs an interactive terminal and tools enabled.");
        var options = selectedTools.Count > 0 ? RunOptions.SelectTools(selectedTools, !Console.IsInputRedirected) :
            skill ? RunOptions.SkillOnly(!Console.IsInputRedirected) :
            recall ? RunOptions.ScrollOnly(!Console.IsInputRedirected) :
            new RunOptions(Interactive: !Console.IsInputRedirected, AllowDelegation: !plain,
            EnableTools: !plain, IncludeWorkspace: !plain);
        if (interactiveAnswers) options = options with { InteractiveAnswers = true };
        if ((plain || recall || skill) && args.TakeWhile(x => x != "--").Contains("--trust-mcp"))
            throw new ArgumentException("MCP servers require full tool access.");
        var runners = new List<string>();
        while (Option(args, "--trust-acp") is { } runner) runners.Add(runner);
        if (runners.Count > 0 && (plain || recall || skill || Console.IsInputRedirected))
            throw new ArgumentException("ACP delegation needs full tool access and an interactive terminal.");
        var cloud = new List<string>();
        while (Option(args, "--trust-cloud") is { } alias) cloud.Add(alias);
        if (cloud.Count > 0 && (plain || recall || skill || Console.IsInputRedirected))
            throw new ArgumentException("Cloud agents require full tool access and an interactive terminal.");
        if (provider != null) host.Provider(provider);
        using var project = projectPath == null ? null : host.OpenProject(Agent.Id, projectPath);
        var chat = id != null ? OwnedChat(id) : host.CreateChat(Agent.Id, providerId: provider);
        if (project != null && (chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false }
            || host.ActiveAdvisor(chat) != null))
            throw new ArgumentException("Choose an active local chat without Advisor for --project.");
        if (options.SelectedToolsOnly && (chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false }
            || host.ActiveAdvisor(chat) != null))
            throw new ArgumentException("Choose an active local chat without Advisor for --tool.");
        if (id != null && provider != null && chat.ProviderId != provider)
            chat = host.Runtime.SetChatProvider(chat, host.Provider(provider));
        Console.Error.WriteLine($"Chat {chat.Id} · {Clean(chat.Name)}");
        if (options.SelectedToolsOnly)
            Console.Error.WriteLine($"Selected tools · {string.Join(", ", options.AllowedTools!)}");
        if (chat.ImportedDialogue) Console.Error.WriteLine("Imported conversation · no workspace access or external tools.");
        if (runners.Count > 0)
        {
            if (chat.AgentId != Agent.Id || chat is not { Channel: "console", Source: "chat", UserId: "local", Archived: false })
                throw new ArgumentException("Choose an active local chat for the selected agent.");
            host.ConnectRunners(chat.AgentId, host.Runners(chat.AgentId).Revision, runners);
        }
        if (cloud.Count > 0)
        {
            var settings = host.CloudRegistry(chat.AgentId);
            host.ConnectCloud(chat.Id, settings.Revision, cloud);
            foreach (var target in settings.Agents.Where(a => cloud.Contains(a.Alias)))
                Console.Error.WriteLine($"Cloud agent · {target.Alias} · {target.RpcUrl} · {target.Auth}");
        }
        if (visual != null)
        {
            if (!Enum.TryParse<VisualEffort>(visual, true, out var effort) || !Enum.IsDefined(effort))
                throw new ArgumentException("Choose low, medium or high for --visual.");
            var agent = host.Agent(chat.AgentId);
            if (!agent.ToolsEnabled || agent.DisabledTools?.Contains(RecallHistory.Definition.Name) == true ||
                !ScrollOptions.Load(Store, agent.Id).Enabled)
                throw new InvalidOperationException("Enable Scroll and recall_history to use Visual Compact.");
            var selected = host.Provider(chat.ProviderId ?? agent.ProviderId);
            Console.Error.WriteLine($"Testing an image with {Clean(selected.Name)}…");
            if (await host.Runtime.ProbeImagesAsync(selected, token, agent.Id))
                options = options with { VisualEffort = effort };
            else Console.Error.WriteLine("The image challenge failed. Keeping history as text.");
        }
        if (origins.Count != 0)
            host.Browser.Enable(chat.AgentId, new(executable, !visible, origins));
        while (Option(args, "--trust-mcp") is { } name)
        {
            var spec = host.Connectors(chat.AgentId).SingleOrDefault(c => c.Name == name)
                ?? throw new ArgumentException("Unknown MCP server.");
            await host.ConnectAsync(chat.AgentId, spec, token);
        }
        var files = new List<Attachment>();
        bool nativePdf = Flag(args, "--native-pdf");
        while (Option(args, "--attach") is { } path)
        {
            await using var file = File.OpenRead(path);
            files.Add(await PawHost.AttachmentAsync(path, file, token, nativePdf));
        }
        if (args is ["--", ..]) args.RemoveAt(0);
        if (project != null)
        {
            Console.Error.WriteLine($"Project · {Clean(project.Directory)} · approved file contents stay in this chat.");
            await ProjectChatAsync(project, chat, string.Join(" ", args), files.Count == 0 ? null : [.. files]);
            return;
        }
        if (chrome != null)
        {
            if (args.Count == 0 || string.Join(" ", args).TrimStart().StartsWith('/') ||
                chat.AgentId != Agent.Id || host.ActiveAdvisor(chat) != null)
                throw new ArgumentException("Supply an ordinary chat message without commands or Advisor for the selected agent.");
            await using var bridge = new Chrome.ChromeBridge();
            var pairing = bridge.Enable(chat, new(chrome));
            Console.Error.WriteLine($"Chrome · {bridge.Status.Origin} · paste this one-use code only into QwenPaw Visible Tab.");
            Console.Error.WriteLine(pairing.Code);
            Console.Error.WriteLine("Keep the popup open and review each request. Approved text goes into this chat.");
            await SendAsync(chat, string.Join(" ", args), files.Count == 0 ? null : [.. files],
                options with { ScopedTools = bridge.BindTools(chat) });
            return;
        }
        if (args.Count > 0 || files.Count > 0)
        {
            await SendAsync(chat, string.Join(" ", args), files.Count == 0 ? null : [.. files], options);
            return;
        }

        if (!Console.IsInputRedirected)
            Console.Error.WriteLine("Type /help for commands, /new for a new conversation or /exit to quit.");
        while (!token.IsCancellationRequested)
        {
            if (!Console.IsInputRedirected) Console.Write("› ");
            var input = await Console.In.ReadLineAsync(token);
            if (input is null or "/exit" or "/quit") break;
            if (string.IsNullOrWhiteSpace(input)) continue;
            if (input == "/browser-resume")
            {
                Print(host.Browser.Resume(chat.AgentId, chat.Id) ? "Browser resumed." : "No pending handoff.");
                continue;
            }
            if (input == "/browser-close")
            {
                await host.Browser.CloseAsync(chat.AgentId, chat.Id);
                Print("Browser closed.");
                continue;
            }
            if (input == "/new")
            {
                chat = await host.NewConversationAsync(chat, token);
                Console.Error.WriteLine($"Chat {chat.Id}");
                continue;
            }
            await SendAsync(chat, input, null, options);
            chat = host.Chat(chat.Id);
        }
    }

    private async Task ProjectChatAsync(ProjectAccess project, ChatSpec chat, string prompt, Attachment[]? files)
    {
        bool session = prompt.Length == 0 && files == null;
        if (session) Console.Error.WriteLine("Type a message for this project or /exit to quit.");
        do
        {
            if (session)
            {
                Console.Write("› ");
                var input = await Console.In.ReadLineAsync(token);
                if (input is null or "/exit" or "/quit") break;
                if (string.IsNullOrWhiteSpace(input)) continue;
                prompt = input;
            }
            string text = prompt.TrimStart();
            if (text.StartsWith('/') && !text.StartsWith("//", StringComparison.Ordinal))
                throw new ArgumentException("Project messages do not run slash commands. Start with // for literal text.");
            if (text.StartsWith("//", StringComparison.Ordinal)) text = text[1..];
            var run = host.StartProjectTurn(project, chat.Id, text, files);
            await WatchRunAsync(chat, run);
        } while (session && !token.IsCancellationRequested);
    }

    private async Task SendAsync(ChatSpec chat, string prompt, Attachment[]? files, RunOptions options)
    {
        if (options.DirectSkillOnly && host.ResolveSkill(chat, prompt) == null)
            throw new ArgumentException("Use --skill-only with a direct skill command such as /[file_reader] <task>.");
        if (!options.SelectedToolsOnly && files == null && await host.ChatCommandAsync(chat, prompt, token) is { } command)
        {
            Print(command);
            return;
        }
        var run = host.StartTurn(chat.Id, prompt, files, options);
        await WatchRunAsync(chat, run);
        await host.WaitForChatTitleAsync(run.Snapshot.Info.Id, token);
    }

    private async Task LoopAsync(List<string> args)
    {
        var id = Option(args, "--chat");
        var provider = Option(args, "--provider");
        var command = LoopCommand.Parse(args) ?? throw new ArgumentException("Choose a goal or mission.");
        if (command.Action == LoopAction.Help) { Print(LoopText.Help(command.Mode)); return; }
        if (id == null && command.Action != LoopAction.Start)
            throw new ArgumentException("Select the original conversation with --chat.");
        if (provider != null) host.Provider(provider);
        var chat = id == null ? host.CreateChat(Agent.Id, providerId: provider) : OwnedChat(id);
        if (provider != null && chat.ProviderId != provider)
            throw new ArgumentException("Use the original conversation's provider or start a new chat.");
        Console.Error.WriteLine($"Chat {chat.Id}");
        if (host.LoopControl(chat, command) is { } control) { Print(control); return; }
        var run = host.StartLoop(chat.Id, "/" + string.Join(" ", args), command, new(!Console.IsInputRedirected));
        await WatchRunAsync(chat, run);
    }

    private async Task WatchRunAsync(ChatSpec chat, LiveRun run)
    {
        using var cancel = token.Register(() => host.Runtime.Stop(chat.Id, run.Snapshot.Info.Id));
        int seen = 0;
        var written = new Dictionary<string, int>();
        var asked = new HashSet<string>();

        void Stream(ChatMessage item)
        {
            if (item.Role != Role.Assistant) return;
            var text = EvictionIndex.VisibleText(item);
            int length = written.GetValueOrDefault(item.Id);
            if (text.Length > length) Console.Write(Clean(text[length..]));
            if (!item.IsPartial && text.Length != 0) Console.WriteLine();
            written[item.Id] = text.Length;
        }

        await foreach (var state in run.WatchAsync())
        {
            if (state.Messages != seen || state.IsTerminal)
            {
                var history = Store.Messages(chat.Id, state.Info.Id, limit: 1001, oldestFirst: true);
                foreach (var row in history.Where(r => r.Message.Role == Role.Assistant && !r.Message.IsPartial))
                {
                    if (written.GetValueOrDefault(row.Message.Id) == -1) continue;
                    Stream(row.Message);
                    written[row.Message.Id] = -1;
                }
                seen = state.Messages;
            }
            if (state.Partial != null && written.GetValueOrDefault(state.Partial.Id) != -1) Stream(state.Partial);
            if (state.Approval is { } decision && asked.Add(decision.Id))
            {
                Console.Error.WriteLine($"\n{Clean(decision.Call.Name)}");
                if (!decision.LocalOnly) Console.Error.WriteLine(Clean(decision.Call.Arguments));
                if (decision.Warning != null) Console.Error.WriteLine(Clean(decision.Warning));
                Console.Error.Write("Allow this call once? [y/N] ");
                var input = await Console.In.ReadLineAsync(token);
                host.Tasks.Decide(decision, input?.Trim() is "y" or "Y" or "yes");
            }
        }
        token.ThrowIfCancellationRequested();
        var result = await run.Completion;
        var background = host.Offloads.WaitAsync(chat.Id, token);
        if (!background.IsCompleted)
            Console.Error.WriteLine("Finishing background tools. Use task list to check progress or Ctrl+C to stop.");
        await background;
        if (result.State != RunState.Completed)
            throw new InvalidOperationException(result.Error ?? result.State.ToString());
    }

    private async Task ChatsAsync(string[] args)
    {
        switch (args)
        {
            case [] or ["list"] or ["list", "all"]:
                Json(Store.Chats(Agent.Id, args.Length > 1));
                return;
            case ["create", .. var parameters]:
                var creationArgs = parameters.ToList();
                var provider = Option(creationArgs, "--provider");
                if (provider != null) host.Provider(provider);
                var name = creationArgs.Count == 0 ? "New chat" : string.Join(" ", creationArgs).Trim();
                ArgumentException.ThrowIfNullOrWhiteSpace(name);
                Json(host.CreateChat(Agent.Id, name, provider));
                return;
            case ["search", .. var words] when words.Length > 0:
                Json(Store.Search(Agent.Id, string.Join(" ", words)));
                return;
            case ["find", .. var findArgs]:
                var fields = findArgs.ToList();
                var archived = Flag(fields, "--archived");
                var scope = Option(fields, "--chat");
                var before = Option(fields, "--before") is { } cursor
                    ? long.Parse(cursor, CultureInfo.InvariantCulture) : long.MaxValue;
                if (fields.FirstOrDefault() == "--") fields.RemoveAt(0);
                var query = string.Join(' ', fields);
                ArgumentException.ThrowIfNullOrWhiteSpace(query);
                var page = await Store.SearchMessagesAsync(Agent.Id, query, archived, scope, before,
                    cancellationToken: token, visibleText: EvictionIndex.VisibleText);
                Json(new
                {
                    hits = page.Hits.Select(hit => new { chatId = hit.Chat.Id, hit.Chat.Name, hit.Seq, hit.MessageId,
                        hit.Role, hit.CreatedAt, hit.Snippet, hit.MatchStart, hit.MatchLength }),
                    page.NextBefore, page.SkippedLargeMessages
                });
                return;
            case ["show", var id]:
                Print(host.ExportChat(OwnedChat(id).Id));
                return;
            case ["files", var id]:
                Json(host.ReceivedFiles(OwnedChat(id).Id));
                return;
            case ["save", var id, var file, var destination]:
                var bytes = await host.ReadReceivedAsync(OwnedChat(id).Id, file, token);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                await using (var stream = new FileStream(destination, options))
                    await stream.WriteAsync(bytes, token);
                Print(Path.GetFullPath(destination));
                return;
            case ["forget-file", var id, var file, "--confirm"]:
                host.RemoveReceived(OwnedChat(id).Id, file);
                return;
            case ["export", var id, var path]:
                var content = host.ExportChat(OwnedChat(id).Id, path.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
                await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                await using (var output = new StreamWriter(stream))
                    await output.WriteAsync(content.AsMemory(), token);
                Print(Path.GetFullPath(path));
                return;
            case ["delete", var id, "--confirm"]:
                await host.DeleteConversationAsync(OwnedChat(id).Id);
                return;
            case ["archive" or "restore", var id]:
                Json(await host.ArchiveConversationAsync(OwnedChat(id).Id, args[0] == "archive"));
                return;
            case ["model", var id, var providerId]:
                Json(host.Runtime.SetChatProvider(OwnedChat(id), providerId == "--default" ? null : host.Provider(providerId)));
                return;
            case ["reasoning", var id, .. var values] when values.Length <= 1:
                var target = OwnedChat(id);
                var profile = host.Provider(target.ProviderId ?? Agent.ProviderId);
                if (values.Length > 0)
                    target = host.Runtime.SetChatReasoning(target, profile, values[0] == "--default" ? null : values[0]);
                Json(ConversationReasoning.Describe(target, profile));
                return;
            case ["fork", var id, var number, .. var title]:
                var source = OwnedChat(id);
                var seq = long.Parse(number, CultureInfo.InvariantCulture);
                var row = Store.Rows(id, seq, seq).SingleOrDefault() ?? throw new ArgumentException("Sequence not found.");
                Json(Store.Fork(id, row.Message.Id, title.Length == 0 ? "Fork of " + source.Name : string.Join(" ", title)));
                return;
            case [var action, var id, .. var tail]:
                var chat = OwnedChat(id);
                chat = action switch
                {
                    "pin" or "unpin" => Store.UpdateChatDetails(chat, pinned: action == "pin"),
                    "rename" when tail.Length > 0 => Store.UpdateChatDetails(chat, name: string.Join(" ", tail)),
                    _ => throw new ArgumentException("Check the chats command and arguments.")
                };
                Json(chat);
                return;
            default: throw new ArgumentException("See qwenpaw help for chat management.");
        }
    }

    private void History(string id, string[] args)
    {
        var chat = OwnedChat(id);
        if (args.Length == 0)
        {
            Json(Store.Rows(id));
            return;
        }
        var list = args.ToList();
        if (list[0] == "sql")
        {
            var session = Option(list, "--session");
            long? lo = Option(list, "--lo") is { } first ? long.Parse(first, CultureInfo.InvariantCulture) : null;
            long? hi = Option(list, "--hi") is { } last ? long.Parse(last, CultureInfo.InvariantCulture) : null;
            if (list.Count != 2) throw new ArgumentException("Supply one quoted SELECT over history.");
            var settings = ScrollOptions.Load(Store, chat.AgentId);
            var analysis = new QwenPaw.Data.HistoryAnalysis(new(Store, chat, settings), settings.RecallPageBytes);
            Print(analysis.ReadForDisplay(list[1], session, lo, hi, !Store.HasActiveRun(chat.Id), token));
            return;
        }
        var (query, json) = HistoryArguments.Parse(args);
        var page = new ScrollContextManager(Store, chat).Recall.ReadForInspection(query, Store.HasActiveRun(chat.Id), token);
        if (json)
            Json(new { page.Text, page.NextCursor, attachments = page.Attachments?.Select(a => new { a.Name, a.MediaType }) });
        else Print(page.ToString());
    }

    private static bool On(string value) => value switch
    {
        "on" => true, "off" => false, _ => throw new ArgumentException("Choose on or off.")
    };

    private void Scroll(string[] args)
    {
        var current = ScrollOptions.Load(Store, Agent.Id);
        var options = args switch
        {
            [] => current,
            [var value] => current with { Enabled = On(value) },
            ["summaries", var value] => current with { GenerateSummaries = On(value) },
            ["long-results", var value] => current with { KeepLongToolResults = On(value) },
            ["preview", "on" or "off"] => current with { PruneToolResults = On(args[1]) },
            ["preview", var bytes] => current with
            {
                PruneToolResults = true,
                ToolPreviewBytes = int.Parse(bytes, NumberStyles.None, CultureInfo.InvariantCulture)
            },
            ["page", var bytes] => current with
            {
                RecallPageBytes = int.Parse(bytes, NumberStyles.None, CultureInfo.InvariantCulture)
            },
            ["timeout", var seconds] => current with
            {
                SummaryTimeoutSeconds = double.Parse(seconds, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture)
            },
            ["queries", var value] => current with { EnableHistoryQueries = On(value) },
            ["retention", var days] => current with
            {
                HistoryRetentionDays = int.TryParse(days, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
                    ? n : throw new ArgumentException("Choose 0 through 36500 days for Scroll recall.")
            },
            ["cross-agent", var value] => current with { AllowCrossAgentRecall = On(value) },
            ["summary-model", var id] => current with { SummaryProviderId = id == "auto" ? null : host.Provider(id).Id },
            ["budget", var trigger, var reserve] => current with
            {
                TriggerRatio = double.Parse(trigger, CultureInfo.InvariantCulture),
                ReserveRatio = double.Parse(reserve, CultureInfo.InvariantCulture)
            },
            _ => throw new ArgumentException("See qwenpaw help for Scroll settings.")
        };
        if (args.Length > 0) options.Save(Store, agentId);
        Json(options);
    }
}
