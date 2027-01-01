using QwenPaw.Loops;

namespace QwenPaw.Host;

public sealed partial class PawHost
{
    // Match BindToolsAsync without opening any service. Chat grants and live connections stay conditional.
    private IEnumerable<CatalogSpec> IntegrationCatalog(string agentId)
    {
        const ToolAvailability conditional = ToolAvailability.Conditional;
        static ToolAvailability Feature(bool enabled, ToolAvailability available = ToolAvailability.Ready) =>
            enabled ? available : ToolAvailability.IntegrationOff;

        yield return new("set_user_timezone", "Runtime", "Set the profile time zone for clocks and new schedules.", true, conditional);
        yield return new("create_goal", "Runtime", "Propose a goal for the user to start separately.", true,
            LoopOptions.Load(Store, agentId).CreateGoal ? conditional : ToolAvailability.LoopOff);
        var schedules = Feature(Store.Setting("scheduling-tools:" + agentId) == "1");
        yield return new("list_schedules", "Runtime", "List this agent’s scheduled tasks.", false, schedules);
        yield return new("schedule_task", "Runtime", "Schedule an agent prompt once or on a recurring schedule.", true, schedules);

        var web = WebOptions(agentId);
        yield return new("web_search", "Web", "Send a search query to the selected web provider.", true,
            Feature(web.SearchEnabled, web.PrivateSearchKey ? conditional : ToolAvailability.Ready));
        yield return new("web_fetch", "Web", "Read a public web page as text or Markdown.", true, Feature(web.FetchEnabled));
        yield return new("browser", "Web", "Interact with allowed sites in a separate guest browser.", true,
            Feature(Browser.IsEnabled(agentId), conditional));
        yield return new("chrome_tab", "Web", "Inspect or scroll the shared tab or read a selection. Each request needs approval in Chrome.",
            false, conditional);
        yield return new("computer_use", "Apps", "Inspect and control approved applications during a computer task.", true, conditional);

        // Documents check the workspace policy. Media also checks the agent’s read_file preference.
        var denied = ReadSecurity(Store.Setting("security:" + agentId)).DeniedTools ?? [];
        var read = denied.Contains("read_file") ? ToolAvailability.Security : ToolAvailability.Ready;
        var write = denied.Contains("write_file") ? ToolAvailability.Security : ToolAvailability.Ready;
        bool documents = DocumentToolsEnabled(agentId);
        yield return new("read_document", "Files", "Preview text from a workspace PDF, DOCX, PPTX or XLSX file.", true,
            Feature(documents, read));
        yield return new("create_document", "Files", "Create a workspace PDF, DOCX, PPTX or XLSX file without overwriting.", true,
            Feature(documents, write));
        var media = Feature(MediaToolsEnabled(agentId), read == ToolAvailability.Security ? read :
            Agent(agentId).DisabledTools?.Contains("read_file") == true ? ToolAvailability.FileAccess : conditional);
        yield return new("view_image", "Media", "Attach a workspace image for the model to inspect.", true, media);
        yield return new("view_audio", "Media", "Attach workspace audio or transcribe it locally.", true, media);
        yield return new("view_video", "Media", "Attach a workspace video for a compatible model.", true, media);
        yield return new("send_file_to_user", "Media", "Deliver one supported workspace file to this chat.", true, media);

        yield return new("delegate_external_agent", "Agents", "Work with an owner-configured ACP runner in a local chat.", true,
            Feature(ConnectedRunners(agentId).Count > 0, conditional));
        var cloud = Feature(_cloud.Values.Any(connection => connection.Chat.AgentId == agentId), conditional);
        yield return new("a2a_list", "Agents", "List configured cloud agent aliases and cached summaries.", false, cloud);
        yield return new("a2a_discover", "Agents", "Fetch a configured cloud agent’s public card.", true, cloud);
        yield return new("a2a_call", "Agents", "Send a message to a cloud agent that may incur costs or change resources.", true, cloud);

        var team = Feature(TeamTools(agentId), conditional);
        yield return new("chat_with_agent", "Agents", "Ask another local agent and wait for a reply.", true, team);
        yield return new("submit_to_agent", "Agents", "Send a task to another local agent and return its ID.", true, team);
        yield return new("spawn_subagent", "Agents", "Start one or more workers in this agent’s workspace.", true, team);
        yield return new("check_agent_task", "Agents", "Read a task’s progress or completed result.", false, team);
        yield return new("list_agent_tasks", "Agents", "List agent tasks belonging to this chat.", false, team);
        yield return new("wait_agent_tasks", "Agents", "Wait for any or all selected tasks to finish.", false, team);
        yield return new("cancel_agent_task", "Agents", "Cancel a task and optionally stop its child tasks.", true, team);

        yield return new("proposal_choice", "Apps", "Draft cloud resource options and cost estimates for owner review.", true, conditional);
        yield return new("manage_prd", "Apps", "Draft or revise project requirements and stories for owner review.", true, conditional);
        yield return new("creator_project", "Apps", "Read the selected Creator project, assets, script and shots.", true, conditional);
        yield return new("creator_asset", "Apps", "Preview a selected image or text source in the Creator project.", true, conditional);
        yield return new("creator_propose", "Apps", "Submit a Creator project edit for human review.", true, conditional);
        yield return new("data_list", "Apps", "List the datasets and tables selected for this chat.", true, conditional);
        yield return new("data_schema", "Apps", "Read a selected dataset’s schema, notes and foreign keys.", true, conditional);
        yield return new("data_query", "Apps", "Run a bounded SQLite SELECT on a selected snapshot and save the result.", true, conditional);
        yield return new("data_history", "Apps", "Review recent analyses of a selected dataset.", true, conditional);
        yield return new("data_result", "Apps", "Read a page of a saved query result.", true, conditional);
        yield return new("data_chart", "Apps", "Render a bar or line chart from a saved result.", true, conditional);
        yield return new("data_export", "Apps", "Export saved rows as CSV, JSON or Markdown.", true, conditional);

        var mail = Feature(Mail(agentId)?.EnableTools == true, conditional);
        yield return new("check_auth", "Apps", "Check IMAP and SMTP sign-in for the configured mailbox.", true, mail);
        yield return new("list_folders", "Apps", "List personal mailbox folders.", true, mail);
        yield return new("list_messages", "Apps", "List recent email headers without message bodies.", true, mail);
        yield return new("get_message", "Apps", "Read an email body and attachment details.", true, mail);
        yield return new("get_attachment", "Apps", "Read an email attachment or save it to the workspace.", true, mail);
        yield return new("search_messages", "Apps", "Find mail by keyword, sender or date.", true, mail);
        yield return new("create_mailbox", "Apps", "Show mailbox registration instructions for a supported provider.", true, mail);
        yield return new("list_threads", "Apps", "List recent email threads from Inbox and Sent.", true, mail);
        yield return new("search_threads", "Apps", "Search email threads by keyword.", true, mail);
        yield return new("get_thread", "Apps", "Read the message headers in an email thread in order.", true, mail);
        yield return new("get_mailbox_stats", "Apps", "Summarize mailbox activity, correspondents and replies.", true, mail);
        yield return new("send_message", "Apps", "Send a plain text email to the listed recipients.", true, mail);
        yield return new("reply_message", "Apps", "Reply to one email.", true, mail);
        yield return new("forward_message", "Apps", "Forward the complete email and all its attachments.", true, mail);
        yield return new("mark_messages", "Apps", "Change read or flag status for selected emails.", true, mail);
        yield return new("move_message", "Apps", "Move an email to a folder, creating the folder if needed.", true, mail);
        yield return new("create_folder", "Apps", "Create a personal mailbox folder.", true, mail);
        yield return new("update_thread", "Apps", "Add or remove labels on an email thread.", true, mail);
        yield return new("delete_message", "Apps", "Permanently delete the selected email.", true, mail);
        yield return new("delete_thread", "Apps", "Move all indexed messages in an email thread to Trash.", true, mail);
    }
}
