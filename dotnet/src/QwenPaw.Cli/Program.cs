using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using QwenPaw.Core;
using QwenPaw.Host;
using QwenPaw.ManagementApi;
using QwenPaw.Portability;
using QwenPaw.Scroll;
using QwenPaw.Storage;

namespace QwenPaw.Cli;

public sealed partial class Program(PawHost host, string agentId, CancellationToken token)
{
    private PawStore Store => host.Store;
    private AgentProfile Agent => host.Agent(agentId);
    private static void Json<T>(T value) => Console.WriteLine(JsonSerializer.Serialize(value, PawHost.Json));
    private static void Print(string? value) => Console.WriteLine(Clean(value));
    private static string Clean(string? value) => new((value ?? "").Where(c => !char.IsControl(c) || c is '\n' or '\t').ToArray());
    private static bool Flag(List<string> args, string name)
    {
        int index = args.IndexOf(name);
        if (index < 0 || args.IndexOf("--") is >= 0 and var end && end < index) return false;
        args.RemoveAt(index);
        return true;
    }
    private static string? Option(List<string> args, string name)
    {
        int end = args.IndexOf("--");
        int i = args.IndexOf(name, 0, end < 0 ? args.Count : end);
        if (i < 0) return null;
        if (i + 1 == args.Count) throw new ArgumentException($"Supply a value for {name}.");
        var value = args[i + 1];
        args.RemoveRange(i, 2);
        return value;
    }

    public static async Task<int> Main(string[] args)
    {
        // Chrome owns stdout. Do not initialize a profile, emit a BOM or log messages on this path.
        if (args is [var origin, ..] && origin.StartsWith("chrome-extension://", StringComparison.Ordinal))
            return await Chrome.ChromeNativeHost.RunAsync(origin, Console.OpenStandardInput(), Console.OpenStandardOutput());
        Console.OutputEncoding = Encoding.UTF8;
        bool interactive = !Console.IsInputRedirected && !Console.IsOutputRedirected &&
            Environment.GetEnvironmentVariable("TERM") != "dumb";
        if (args is ["--help"] or ["-h"] or ["help"] || args.Length == 0 && !interactive)
        {
            Console.WriteLine(Help);
            return 0;
        }
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += handler;
        try
        {
            if (args is ["chrome", .. var chrome]) return ExportChrome(chrome);
            if (args is ["hub", .. var hub]) return await Hub.RunAsync(hub, stop.Token);
            var list = args.ToList();
            var profile = Option(list, "--profile");
            var agent = Option(list, "--agent");
            if (DesktopLaunch.Requested(list)) return DesktopLaunch.Run(args);
            if (agent != null && list is ["stats", ..] && list.Contains("--all-agents-trend"))
                throw new ArgumentException("Use --all-agents-trend without an agent selection.");
            if (list is ["doctor", ..])
            {
                var chat = Option(list, "--chat");
                var json = Flag(list, "--json");
                if (list.Count != 1) throw new ArgumentException("Use doctor [--chat <id>] [--json].");
                var report = await Diagnostics.PawDoctor.InspectAsync(profile ?? PawHost.DefaultRoot, agent, chat, stop.Token);
                if (json) Json(report);
                else Print(report.Format());
                return report.Healthy ? 0 : 1;
            }
            if (list is ["profile", .. var transfer])
            {
                Transfer(transfer.ToArray(), profile ?? PawHost.DefaultRoot, stop.Token);
                return 0;
            }
            await using var app = new PawHost(profile);
            if (list.Count == 0 && interactive) list.Add("tui");
            if (list is ["."]) list.Insert(0, "tui");
            if (list is ["tui", ..])
            {
                var resume = Option(list, "--resume");
                if (list.Count > 2 || list.Count == 2 && list[1].StartsWith('-'))
                    throw new ArgumentException("Usage: tui [directory] [--resume <chat id>]");
                return await Tui.TerminalApp.RunAsync(app, agent, resume, stop.Token, list.ElementAtOrDefault(1));
            }
            var program = new Program(app, agent ?? app.CurrentAgent.Id, stop.Token);
            await program.DispatchAsync([.. list]);
            return 0;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("QwenPaw · " + Clean(ex.Message));
            return 1;
        }
        finally { Console.CancelKeyPress -= handler; }
    }

    private async Task DispatchAsync(string[] args)
    {
        switch (args)
        {
            case ["init"]:
                Json(new { profile = host.Root, agent = Agent, workspace = host.Workspace(agentId).Root,
                    providers = Store.Providers().Select(p => new { p.Id, p.Model, keyConfigured = p.KeyVariable == null
                        ? (bool?)null : !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(p.KeyVariable)) }),
                    localModel = host.Models.IsReady, localPlatform = host.Models.Installer.Platform,
                    scroll = ScrollOptions.Load(Store, agentId), activeRuns = host.Runtime.Active.Count });
                return;
            case ["chat", .. var chat]:
                await ChatAsync([.. chat]);
                return;
            case ["mobile", .. var mobile]:
                await MobileAsync(mobile);
                return;
            case ["goal" or "mission", ..]:
                await LoopAsync([.. args]);
                return;
            case ["modes", .. var modes]:
                await ModesAsync([.. modes]);
                return;
            case ["cloud", "plans", var chatId, .. var plans]:
                await CloudPlansAsync(OwnedChat(chatId), plans);
                return;
            case ["cloud", .. var cloud]:
                await CloudAgentsAsync(cloud);
                return;
            case ["loop", .. var gates]:
                ConfigureLoop(gates);
                return;
            case ["advisor", .. var advice]:
                ConfigureAdvisor(advice);
                return;
            case ["board" or "kanban", .. var board]:
                await BoardAsync(board);
                return;
            case ["data", .. var data]:
                await AnalyzeAsync(data);
                return;
            case ["documents", .. var documents]:
                await DocumentsAsync(documents);
                return;
            case ["persona", .. var persona]:
                await PersonaAsync(persona);
                return;
            case ["tools", .. var tools]:
                ToolCatalog(tools);
                return;
            case ["agents", .. var agents]:
                await AgentsAsync(agents);
                return;
            case ["guard", .. var guard]:
                await GuardAsync(guard);
                return;
            case ["auth", .. var auth]:
                await AuthAsync([.. auth]);
                return;
            case ["providers" or "models", .. var models]:
                await ProvidersAsync(models);
                return;
            case ["chats", .. var chats]:
                await ChatsAsync(chats);
                return;
            case ["sessions", .. var sessions]:
                await SessionsAsync(sessions);
                return;
            case ["history", var id, .. var recall]:
                History(id, recall);
                return;
            case ["context", var id, .. var rest] when rest is [] or ["--json"]:
                var target = OwnedChat(id);
                var manager = new ScrollContextManager(Store, target);
                var estimate = manager.Estimate(host.Provider(target.ProviderId ?? Agent.ProviderId), token);
                if (args.Length == 3) Json(estimate);
                else Print(manager.Describe(estimate));
                return;
            case ["compact", var id, .. var focus]:
                Print(await host.ChatCommandAsync(OwnedChat(id), "/compact " + string.Join(' ', focus), token));
                return;
            case ["decision", .. var decision]:
                await DecisionsAsync([.. decision]);
                return;
            case ["proactive", .. var proactive]:
                await ProactiveAsync(proactive);
                return;
            case ["titles", .. var titles]:
                var currentTitles = host.ChatTitles(agentId);
                var nextTitles = titles switch
                {
                    [] => currentTitles,
                    ["on"] => currentTitles with { Enabled = true },
                    ["off"] => currentTitles with { Enabled = false },
                    ["on", var timeout] => new ChatTitleOptions(true, double.Parse(timeout,
                        System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture)),
                    _ => throw new ArgumentException("Use titles, titles on [timeout-seconds], or titles off.")
                };
                if (titles.Length != 0) host.SetChatTitles(agentId, nextTitles);
                Json(nextTitles);
                return;
            case ["scroll", .. var options]:
                Scroll(options);
                return;
            case ["skills", "pool", .. var pool]:
                await SkillPoolAsync([.. pool]);
                return;
            case ["skills", .. var skills]:
                await SkillsAsync(skills);
                return;
            case ["memory", .. var memory]:
                await MemoryAsync(memory);
                return;
            case ["embeddings", .. var embeddings]:
                await EmbeddingsAsync([.. embeddings]);
                return;
            case ["voice", .. var voice]:
                await VoiceAsync([.. voice]);
                return;
            case ["media", "tools", "on" or "off"]:
                host.EnableMediaTools(Agent.Id, args[2] == "on");
                return;
            case ["media", "tools"]:
                Json(new { enabled = host.MediaToolsEnabled(Agent.Id) });
                return;
            case ["files", .. var files]:
                await FilesAsync(files);
                return;
            case ["checkpoints" or "checkpoint", .. var checkpoints]:
                await CheckpointsAsync(checkpoints);
                return;
            case ["cron" or "jobs", .. var jobs]:
                await JobsAsync(jobs);
                return;
            case ["heartbeat", .. var heartbeat]:
                await HeartbeatAsync([.. heartbeat]);
                return;
            case ["mcp", .. var mcp]:
                await McpAsync(mcp);
                return;
            case ["channels", .. var channels]:
                await ChannelsAsync(channels);
                return;
            case ["receipts", .. var receipts]:
                await ReceiptsAsync([.. receipts]);
                return;
            case ["timezone"] or ["timezone", "reset"] or ["timezone", "set", _]:
                if (args.Length != 1) host.SetTimeZone(args.Length == 3 ? args[2] : null);
                var zone = host.TimeZone;
                Json(new { timezone = zone.Id, system = host.UsesSystemTimeZone, now = UserTimeZone.Describe(DateTimeOffset.UtcNow, zone) });
                return;
            case ["usage"]:
                Json(Store.Usage(agentId));
                return;
            case ["stats", .. var range]:
                var dates = range.ToList();
                DateOnly? UtcDate(string name) => Option(dates, name) is { } value
                    ? DateOnly.ParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
                var end = UtcDate("--to") ?? DateOnly.FromDateTime(DateTime.UtcNow);
                var start = UtcDate("--from") ?? (end.DayNumber < 30 ? DateOnly.MinValue : end.AddDays(-30));
                bool overall = Flag(dates, "--all-agents-trend");
                if (dates.Count != 0) throw new ArgumentException("See qwenpaw help for stats filters.");
                if (overall) Json(await Store.OverallAgentActivityAsync(start, end, token));
                else Json(await Store.AgentStatsAsync(Agent.Id, start, end, token));
                return;
            case ["usage", "report", .. var filters]:
                var reportOptions = filters.ToList();
                DateOnly? Day(string name) => Option(reportOptions, name) is { } value
                    ? DateOnly.ParseExact(value, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : null;
                var reportZone = Option(reportOptions, "--timezone") switch
                {
                    null => TimeZoneInfo.Utc,
                    "-" => host.TimeZone,
                    var value => UserTimeZone.Resolve(value)
                };
                var filter = new UsageFilter(agentId, Option(reportOptions, "--chat"), Day("--from"), Day("--to"),
                    Option(reportOptions, "--provider"), Option(reportOptions, "--model"), Option(reportOptions, "--purpose"), reportZone);
                if (reportOptions.Count != 0) throw new ArgumentException("See qwenpaw help for usage report filters.");
                Json(await Store.UsageReportAsync(filter, token));
                return;
            case ["inbox", .. var inbox]:
                Inbox(inbox);
                return;
            case ["task", .. var tasks]:
                await TasksAsync(tasks);
                return;
            case ["env", .. var variables]:
                await VariablesAsync(variables);
                return;
            case ["team", .. var team]:
                await TeamAsync([.. team]);
                return;
            case ["mailbox", .. var mail]:
                await MailboxAsync(mail);
                return;
            case ["creator", .. var creator]:
                await CreatorAsync([.. creator]);
                return;
            case ["web", .. var web]:
                Web(web);
                return;
            case ["plugins", .. var plugins]:
                Plugins(plugins);
                return;
            case ["acp", .. var acp]:
                await AcpAsync(acp);
                return;
            case ["coding", .. var coding]:
                await CodingAsync([.. coding]);
                return;
            case ["import", "codex" or "qoder" or "drafts" or "discard", ..]:
                ImportAgentAssets(args[1..]);
                return;
            case ["import", var source]:
                Json(Store.ImportUpstream(source, Agent.Id));
                return;
            case ["backup", var file]:
                Store.Backup(file);
                Print(Path.GetFullPath(file));
                return;
            case ["restore", var file, "--replace"]:
                Store.Restore(file);
                Print("Database restored.");
                return;
            case ["app" or "serve", .. var ports] when ports.Length <= 1:
                string secret = Environment.GetEnvironmentVariable("QWENPAW_API_TOKEN") ??
                    throw new ArgumentException("Set QWENPAW_API_TOKEN before starting the API.");
                await using (var app = DesktopApi.Build(host, secret, ports.Length == 0 ? 8088 : int.Parse(ports[0])))
                {
                    host.StartSchedules();
                    await app.RunAsync(token);
                }
                return;
            default:
                throw new ArgumentException("Unknown command. Run qwenpaw help to see the available commands.");
        }
    }

    private const string Help = """
        QwenPaw · .NET 11

        qwenpaw [--profile <directory>] [--agent <id>] <command>

        init                                           Initialize a profile and show configuration
        desktop [--profile <directory>]                Open the packaged Avalonia app
        doctor [--chat <id>] [--json]                  Read-only local checks, including Scroll and model settings
        chat [--chat <id>] [--provider <id>] [--no-tools|--scroll-only] [prompt]
        chat --list-tools                     List selectable built-ins and their estimated prompt sizes
        chat --tool <name> [--tool <name>] [prompt]  Limit this chat invocation to the selected tools
        chat [--openui]                       Allow interactive answer blocks. The CLI shows their source.
        chrome export <new-directory>         Write the companion extension and host manifest next to each other.
        chat --chrome-tab <origin> <message>  Request one turn with a visible HTTPS tab. Confirm each step in Chrome.
        goal|mission [--chat <id>] [--provider <id>] <objective> [--max-iterations <n>] [--max-tokens <n>]
        goal|mission --chat <id> status|list|pause|resume|cancel [loop-id]
        mission --chat <id> confirm <loop-id> --revision <n>
        modes show|on|off
        modes <autopilot|ralph|ultraqa|ultrawork|team> [--chat <id>] [--provider <id>] <objective or action>
        modes review-reset <chat-id> <workflow-id> <revision> <pending-attempt-id>
        cloud plans <chat-id> [show [revision]|on|off|history]
        cloud plans <chat-id> compare <revision> <rows.json> [names.json] | edit <revision> <prd.json>
        cloud plans <chat-id> choose <revision> <number> [notes] | feedback <revision> <text> | decline <revision> [reason]
        cloud plans <chat-id> review <revision> [notes] | passed <revision> <story-id>...
        cloud list | catalog | inspect <alias> | remove <alias>
        cloud register <alias> <https-url> [--auth bearer|api-key|gateway --key-variable NAME] [--timeout 1..300] [--no-stream]
        chat [--trust-cloud <alias>]                  Repeat for selected agents in this interactive chat
        advisor show|on|off                  Use /advisor <task> or /advisor on|off|status|transcript in chat
        advisor models <advisor|default> <worker|default>   Provider IDs, default follows the chat model
        advisor thinking inherit|off|low|medium|high
        advisor plan|followup|consult on|off
        advisor limits <consults> <recent-messages> <timeout-seconds>
        advisor triggers <consecutive> <window-size> <failures> <cooldown> <max-interventions>
        loop show | repetition on|off | batches on|off | rubric on [count] | rubric off | prompt <text> | create-goal on|off
        chat --visual low|medium|high [prompt]       Test image support and enable Visual Compact
        guard show | test | isolation on|off | apply <policy.json> | inspect <tool> '<arguments-json>'
        auth model <id> status|logout|login [--config <public-client.json>] [--device]
        auth model codex status                  Check the existing CLI login without making a model request
        auth mcp <id> status|logout|login [--client <id>|--register] [--issuer <url>] [--scope <scopes>]
        tui [directory] [--resume <chat id>]          Open the terminal. Use qwenpaw . for the current project.
        chat --project <directory> <message>         Review file operations in an interactive terminal
        hub help                                     Trusted loopback team service
        mobile status | enroll <name> | bind | login | logout | revoke --confirm
        mobile new <provider> [name] | list | connect <mobile-chat-id>
        chat --browser-origin <origin> [--browser-executable <path>] [--show-browser] [prompt]
        embeddings show | check | off
        embeddings set <backend> <url> <model> <dimensions> [--key-env <name>] [--send-dimensions]
        voice show | off | transcribe <file>
        media tools [on|off]                  Approve local media reads and file deliveries individually
        voice remote <url> <model> [--key-env <name>] [--language <code>]
        voice local <whisper-cli> <model file> [--ffmpeg <path>] [--language <code>]
             [--attach <path>] [--trust-mcp <name>]     Repeat for additional files or servers
             [--native-pdf]                             Send original PDFs to a compatible provider
             [--no-tools]                               Omit tools and automatic workspace context
             [--skill-only]                             Load one reviewed skill, then answer without tools
        agents list | use <id> | add <id> <name> <provider> [instructions]
        agents model <provider> | tools on|off | shell on|off | delete <id> --confirm
        tools [list [query]] | enable <id> | disable <id> | enable-all | disable-all
        models list | catalog | install | discover <id> | use <id>
        models local list | add <alias> <file.gguf> [--sha256 <digest>] | validate <alias>
        models local install-runtime <alias> | forget <alias> --confirm
        models test <id> [--all | --tools --image --video --structured] [--timeout 1..600]
        models threads [auto|1-256]                    CPU threads at the next local engine start
        models preset <id> [model] | add <id> <kind> <url> <model> [key-variable]
        models parameters <id> [json]                  Read or update generation settings on an HTTP model
        chats create [--provider <id>] [name] | list [all] | search <query> | show <id> | export <id> <file.md|file.json>
        chats find [--chat <id>] [--archived] [--before <seq>] <message text>
        chats pin|unpin|archive|restore <id> | rename <id> <title> | delete <id> --confirm
        chats model <id> <provider-id|--default>       Pin a model or follow the agent's default
        chats reasoning <id> [<effort>|--default]     Inspect or change reasoning for this chat and model
        chats fork <id> <seq> [title]
        chats files <id> | save <id> <file-id> <new-path> | forget-file <id> <file-id> --confirm
        sessions list [--name <query>] [--user <query>] [--channel <name>] [--archived]
                      [--offset N] [--limit N] [--created] [--ascending]
        sessions delete <id> <revision> [<id> <revision> ...] --confirm
        titles [on [timeout-seconds]|off]              Optional model-generated conversation titles
        context <chat> [--json] | compact <chat> [focus] | scroll [on|off|summaries on|off|budget <trigger> <reserve>]
        scroll queries on|off                     Allow read-only history queries in local tool-enabled chats
        scroll retention <days>                   Limit Scroll recall to the last 1–36500 days, or 0 for unlimited
        scroll cross-agent on|off                 Allow structured recall across your local agents
        scroll summary-model <provider-id|auto>       Select the model that sees older conversation excerpts
        scroll timeout <seconds>                  Total summary budget, greater than 0 through 3600
        scroll preview on|off|<bytes>             Tool preview limit from 512 to 4000000 UTF-8 bytes
        scroll long-results on|off               Keep longer local file and shell results in the transcript
        scroll page <bytes>                       Recall response size from 512 to 100000 UTF-8 bytes
        decision show | clear | configure <loopback-url> <model> [--key-variable NAME]
        decision install | managed | test                       Download Piccolo, select it or run a synthetic review
        decision review on|off | compaction on|off | limits <drop-probability> <preserve-recent> <preview-characters>
        decision timeouts <review-seconds> <compaction-seconds>     Up to 300 seconds each
        proactive <chat-id> [status|on|off|1-1440|check]   Suggestions go to the local inbox
        history <chat> [search [words] [--on DATE|--from DATE --to DATE] [--kind <kind>] [--limit N]]
        history <chat> expand <lo> [hi] | tool <call-id> [--seq N] | sessions [--limit N]
        history <chat> session <session-id> [--lo N] [--hi N] | agents [--limit N]
          Use --session <id> --source-agent <agent-id>|--all-agents --cursor <value> --json for structured reads
          Kinds are model_turn, context_msg and tool_result. Use -- before literal search words starting with --.
        history <chat> days <start> <end> [--inclusive] [--json]
        history <chat> sql <select> [--session <id>] [--lo <seq>] [--hi <seq>]
        files list [path] | read <path> | put <source> <path> | mkdir <path> | delete <path> --confirm
        documents tools on|off | read <path> | create <file> <title> <text> | draft <file> <draft.json>
        persona show | preview | list | files [names...] | defaults | language en|zh|ru
        persona onboarding on|off | memory on|off
        data list | tables <db> | csv <id> <file> | sqlite <id> <db> <tables...> | show <id>
        data query <id> <sql> [rows] | history <id> | result <id> <trace> | remove <id> --confirm
        data export <id> <trace> csv|markdown|json|bar|line <new-file> [x y]
        data link <chat> <dataset-ids...> | unlink <chat> | selected <chat>
        board list | agents | add <title> [description] | assign <id> <agent|none> | edit <id> <title> [description]
        board show|run|cancel|result <id> | due <id> <timestamp|none> | move <id> backlog|todo|review|done
        board delete <id> --confirm | import <issues.json> [--confirm] | serve
        checkpoints list | save [--chat <id>] <name> | timeline [1-200] | diff <target>
        checkpoints auto [on|off] | retention <count> <days> <recovery-days> <max-auto> <debounce-seconds>
        checkpoints reopen <target>                    Fork the conversation at a saved turn
        checkpoints restore <target> [--confirm [--allow-deletes] [paths...]]
        checkpoints gc [--compact] [--confirm <preview-token>] | reset [--confirm <preview-token>]
        skills list | show|enable|disable <skill> | add <name> <file.md> | delete <name> --confirm
        skills search <catalog> [query] | preview <zip> | install|update <zip> <sha256>
        skills scan|history <name> | rollback <name> <revision> [--confirm <sha256>]
        skills pool list [filter] | show|history <name> | builtins [en|zh]
        skills pool save <file.md|file.zip> | upload <skill> | builtin <name> [en|zh]
        skills pool rollback <name> <revision> | remove <name> | sync <name> <agent-id>...
            [--replace <current-revision>] [--apply <review-fingerprint>]
        memory list | search <words> | tags | links <path> | capture <chat> | digest <yyyy-MM-dd> | auto on|off
        memory dream <yyyy-MM-dd> [--model] [hint] | evidence <digest-path> [source-path]
        memory topics <all|personal|procedure|wiki> <words>
        memory powercontext show | test | clear | recall on|off | persist on|off
        memory powercontext configure <url> [--key-variable NAME] [--scope ID]
                            [--timeout 1..60] [--results 1..50] [--bytes 1024..32768]
        memory backend show | test | clear | recall on|off | persist on|off
        memory backend configure adbpg|openviking <url> --key-variable NAME
                          [--timeout 1..300] [--results 1..20] [--bytes 1024..32768] [--isolation on|off]
                          [--tokens 64..32000] [--commit auto|every-turn]
        memory resources papers|finance [--date yyyy-MM-dd] [--topics <comma-list>] [--model] [--force]
                         [--history-days N] [--mirror] [--weekly-weight 0..10] [--hours 1..168]
        memory resources evidence <note>
        memory schedule papers|finance|dream show|run|history|on|off|remove
        memory schedule papers|finance|dream set <cron> [--timezone <zone>] [--paused] [--model]
                         [--hint <dream-focus>] [resource options except --date and --force]
        cron list | add <title> <cron> <zone|-> <prompt> | once <title> <timestamp> <prompt>
        cron history|pause|resume|run|delete <id> | serve | tools on|off
        mcp list | add <name> <https-url> [token-variable] | stdio <name> <executable> [args...]
        mcp discover <name> --trust | remove <name>
        mcp resources|prompts <name> --trust
        mcp read <name> <uri> --trust | prompt <name> <prompt-id> [arguments-json] --trust
        channels list | show|listen <channel>
        receipts list [--channel <name>] [--unresolved] [--limit N] [--offset N]
        receipts show <id> | resolve <id> --confirm       Read a manual verification note from standard input
        team tools on|off | <caller-chat> agents|list|progress|result|cancel [task-id]
        team <caller-chat> ask <agent> [--session <id>] [--request-id <id>] <prompt>
        team <caller-chat> spawn [--fork] [--tools <ids>] [--skills <ids>] <prompt>
        mailbox configure <address> <credential-variable> | tools on|off | show | off | poll | watch
        mailbox approve|block|dismiss <pending> | allow|deny|remove <address-or-domain-rule>
        creator list | new <name> <goal> | show <project> | import <project> <workspace-file>
        creator select <project> [asset-id...] | link <chat> <project> | unlink <chat>
        creator review <project> <proposal> | keep|reject <project> <proposal> | restore <project> <version>
        creator export <project> <bundle|timeline|subtitles|video> <file> [--ffmpeg <path>]
        creator generate <project> gpt|qwen|wan-text|wan-frames|wan-reference --prompt <text> --key-variable NAME
                         [--images <ordered-asset-ids>] [--endpoint <url>] [--timeout <seconds>] [--confirm <sha256>]
                         [--size <size>] [--quality <quality>] [--model <id>] [--count N] [--negative <text>] [--no-extend]
                         [--resolution 720P|1080P] [--ratio 16:9] [--seconds 2..15] [--ffmpeg <path>]
        heartbeat show | on | off | run | history
        heartbeat set <interval-or-cron> [--target main|inbox|last] [--timezone <zone>]
                      [--start HH:mm --end HH:mm] [--timeout <seconds>] [--enable]
        channels configure <channel> <sender-ids> <conversation-ids> [--server <url>] [--bot-id <id>]
            [--account-label <public-label>] [--subscribe <filter> --publish <topic> [--mqtt-auth]]
                           [--port <port>] [--no-mention] [--follow-threads] [--lark]
            [--tenant <azure-tenant>] [--messages-db <file> --imsg <trusted-binary>]
            [--espeak-ng <executable>|--flite <ffmpeg-executable> [--speech-voice <voice>]]
        web [search on|off [AnySearch|Tavily|Firecrawl]|fetch on|off|key profile|environment]
        env status | list | set NAME [--stdin] | delete NAME… | shell allow NAME… | shell clear
        inbox list [unread] | read <id> | clear-unread | trace <run-id> | notifications
        task list | show <id> | run <caller-chat> <target-agent> <prompt>
        task offload [on|off] | output <tool-task-id> | cancel <id>
        acp serve | run <working-dir> <prompt> -- <trusted-executable> [args...]
        acp runners | remove <name>
        acp register <name> <working-dir> [--env <names>] [--timeout <seconds>] -- <trusted-executable> [args...]
        chat [--trust-acp <runner>]                     Interactive local chats only. Repeat to choose more runners.
        plugins list | show|revoke <id> | trust <id> <revision> | enable <id> on|off
        plugins tool <id> <tool> on|off | configure <id> <settings.json>
        coding [--chat <id>] projects | select <path> | clear | enable on|off
        coding [--chat <id>] status | branches | history | diff [path] [--staged|--untracked]
        coding [--chat <id>] init | stage|unstage <path...> | commit <message> | checkout <branch> [--create]
        coding [--chat <id>] worktrees | fork [name] | show <commit>
        profile export <file.zip> | verify <file.zip> | restore <file.zip> <new-directory> [trusted-sha256]
        profile export-agents <file.zip> <agent-ids...>       Omit unrelated agents and shared journals
        profile preview <upstream> [--resume-scroll]
        profile migrate <upstream> <new-directory> <reviewed-fingerprint> [--resume-scroll]
            --resume-scroll trusts matching legacy summaries as background. Use the same choice for both commands.
        usage | import <upstream-workspace> | backup <file> | restore <file> --replace
        timezone [set <IANA-zone>|reset]         Profile time zone for tools and new schedules
        import codex <home> | import qoder <home> [--user-data <directory>]
          Preview a local directory. Repeat with --apply <fingerprint> --item <key> [--item <key> ...]
        import drafts | import discard <draft-key> --confirm
        usage report [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--timezone <zone|->]
                     [--chat ID] [--provider ID] [--model NAME] [--purpose TYPE]
        stats [--from YYYY-MM-DD] [--to YYYY-MM-DD] [--all-agents-trend]    Up to 365 UTC days
        serve [port]                                   Loopback API using QWENPAW_API_TOKEN
        """;

    private static void Transfer(string[] args, string root, CancellationToken token)
    {
        switch (args)
        {
            case ["export", var file]:
                Json(ProfileArchive.Export(root, file, token));
                return;
            case ["export-agents", var file, .. var agents] when agents.Length > 0:
                Json(ProfileArchive.ExportAgents(root, file, agents, token));
                return;
            case ["verify", var file]:
                Json(ProfileArchive.Verify(file, token));
                return;
            case ["restore", var file, var directory, .. var digest] when digest.Length <= 1:
                Json(ProfileArchive.Restore(file, directory, digest.FirstOrDefault(), token));
                return;
            case ["preview", var source, .. var options] when options is [] or ["--resume-scroll"]:
                Json(UpstreamMigration.Preview(source, options.Length != 0, token));
                return;
            case ["migrate", var source, var directory, var fingerprint, .. var flags] when flags is [] or ["--resume-scroll"]:
                Json(UpstreamMigration.Apply(source, directory, fingerprint, flags.Length != 0, token));
                return;
            default: throw new ArgumentException("See qwenpaw help for profile transfer commands.");
        }
    }
}
