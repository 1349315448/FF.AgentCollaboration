namespace FF.AgentCollaboration.Domain;

internal static class CollaborationTools
{
    internal const string ListWindows = "list_windows";
    internal const string ListTopicChat = "list_topic_chat";
    internal const string Send = "send_to_agent";
    internal const string SendLocal = "send_local_message";
    internal const string Help = "collab_help";
    internal const string Read = "collab_read";
    internal const string Call = "collab_call";
    internal const string RequestUserConfirmation = "request_user_confirmation";
    internal const string ListSecrets = "list_secrets";
    internal const string ListSchedules = "list_schedules";
    internal const string ListPlugins = "list_plugins";
    internal const string ListPluginTools = "list_plugin_tools";
    internal const string ActionPlan = "action_plan";
    internal const string CallPluginTool = "call_plugin_tool";
    internal const string NotifyUserEmail = "notify_user_email";
    internal const string Receive = "receive_message";
    internal const string ResumeAfterRestart = "resume_after_restart";
    internal const string ContinueSession = "continue_session";
    internal const string WorkbenchUpdate = "workbench_update";
    internal const string ReportTask = "report_task_status";
    internal const string ShowExternalApproval = "show_external_collaboration_approval";
    internal const string SendPeerFiles = "send_peer_files";
    internal const string ReadDocument = "read_handoff_doc";
    internal const string FinishTopic = "finish_topic";
    internal const string ReadSkill = "read_collaboration_skill";
    internal const string CreateTopicCache = "create_topic_cache";
    internal const string ReleaseTopicCache = "release_topic_cache";
    internal const string ReadProjectSkill = "read_project_skill";
    internal const string ReadTeamSkill = "read_team_skill";
    internal const string ReadDevelopmentSkill = "read_development_skill";
    internal const string KnowledgeSearch = "kb_search";
    internal const string KnowledgeRead = "kb_read";
    internal const string KnowledgeCreate = "kb_create_record";
    internal const string KnowledgeWrite = "kb_write";
    internal const string KnowledgeTeam = "kb_team_context";
    internal const string ReadKnowledgeSkill = "read_knowledge_skill";
    internal const string AvailableEngines = "list_available_engines";
    internal const string ProposeTeam = "propose_team_agents";
    internal const string UpdateTeam = "update_team_context";
    internal static readonly string[] Names =
        [ListWindows, ListTopicChat, Send, SendLocal, Receive, ReportTask, ResumeAfterRestart, ContinueSession, WorkbenchUpdate, ShowExternalApproval, SendPeerFiles, ReadDocument, FinishTopic, ReadSkill,
         KnowledgeSearch, KnowledgeRead, KnowledgeCreate, KnowledgeWrite, KnowledgeTeam, ReadKnowledgeSkill, ReadTeamSkill, ReadDevelopmentSkill, ReadProjectSkill, CreateTopicCache, ReleaseTopicCache, AvailableEngines, ProposeTeam, UpdateTeam];
}
