using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public class AntigravityAcpTests
{
    [Fact]
    public async Task SyntheticAgentExercisesSessionProtocol()
    {
        string node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
        Assert.True(File.Exists(node), "The synthetic ACP fixture requires the installed Node executable.");
        string directory = Path.Combine(Path.GetTempPath(), "multiterminal-acp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "acp"), AgentScript);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var updates = new List<(string Method, JsonElement Data)>();
            var requests = new List<(string Method, JsonElement Data)>();
            using (var client = new AntigravityConversationClient(directory, (method, data) =>
            {
                requests.Add((method, data.Clone()));
                var policy = AntigravityHelperPermissions.LoadManagedTools(Path.GetFullPath(Path.Combine(
                    AppContext.BaseDirectory, "..", "..", "..", "..", "mcp", "managed-scoped-tools.json")));
                string option = AntigravityHelperPermissions.ApprovalOption(data, "conversation-1", "agent-1",
                    "terminal-1", "project-1", null, [], out _, managedTools: policy.Tools);
                return Task.FromResult(option == null ? AntigravityConversationClient.CancelledOutcome()
                    : AntigravityHelperPermissions.Select(option));
            }, node))
            {
                client.Notification += (method, data) => updates.Add((method, data.Clone()));
                await client.OpenAsync(directory, null, CodexPromptService.CommonDelegationGuidance, [], false, timeout.Token);
                Assert.True(client.HasStandingInstructions);
                Assert.Equal("session-1", client.SessionId);
                Assert.Equal("plan", Assert.Single(client.CurrentCatalog.Commands).Name);
                Assert.Equal("task to plan", client.CurrentCatalog.Commands[0].Hint);
                Assert.Equal(new[] { "gemini-a", "claude-b" }, client.CurrentCatalog.Models.Select(x => x.Id));
                Assert.Equal(new[] { "low", "high" }, client.CurrentCatalog.Efforts.Select(x => x.Id));
                await Assert.ThrowsAsync<InvalidOperationException>(() => client.SelectAsync("GEMINI-A", null, timeout.Token));
                Assert.DoesNotContain(ReadLog(directory), x => Method(x) == "session/set_config_option");
                await client.SelectAsync("claude-b", "high", timeout.Token);
                Assert.Equal("claude-b", client.CurrentCatalog.Model);
                Assert.Equal("high", client.CurrentCatalog.Effort);
                string result = await client.SendAsync("/plan investigate the fixture", null, [], "turn-1", timeout.Token);
                Assert.Equal("review", Assert.Single(client.CurrentCatalog.Commands).Name);
                Assert.Equal("end_turn", result);
                Assert.Single(requests);
                Assert.Equal("session/request_permission", requests[0].Method);
                Assert.Equal("session-1", requests[0].Data.GetProperty("sessionId").GetString());
                Assert.Equal(new[] { "first", "second" }, updates.Where(x => x.Method == "item/agentMessage/delta").Select(x => x.Data.GetProperty("delta").GetString()));
                var sessions = await client.ListAsync(directory, timeout.Token);
                Assert.Single(sessions);
                Assert.Equal("session-1", sessions[0].Id);
                Assert.Equal(directory, sessions[0].Directory);
                await client.OpenAsync(directory, "session-1", CodexPromptService.CommonDelegationGuidance, [], false, timeout.Token);
                Assert.Equal("session-1", client.SessionId);
                Assert.Empty(client.CurrentCatalog.Commands);
                await client.SelectAsync("gemini-a", "low", timeout.Token);
                Assert.Equal("gemini-a", client.CurrentCatalog.Model);
                Assert.Equal("low", client.CurrentCatalog.Effort);
                await client.CancelAsync(timeout.Token);
                await client.ListAsync(directory, timeout.Token);
            }
            var log = ReadLog(directory);
            var prompt = Assert.Single(log, x => Method(x) == "session/prompt");
            Assert.Equal("/plan investigate the fixture", prompt.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString());
            var initialize = Assert.Single(log, x => Method(x) == "initialize");
            Assert.Equal(1, initialize.GetProperty("params").GetProperty("protocolVersion").GetInt32());
            var open = Assert.Single(log, x => Method(x) == "session/new");
            var resumed = Assert.Single(log, x => Method(x) == "session/resume");
            Assert.Equal("session-1", resumed.GetProperty("params").GetProperty("sessionId").GetString());
            foreach (var request in new[] { open, resumed })
                Assert.Equal(CodexPromptService.CommonDelegationGuidance,
                    request.GetProperty("params").GetProperty("systemPrompt").GetProperty("content")[0].GetProperty("text").GetString());
            Assert.Equal(4, log.Count(x => Method(x) == "session/set_config_option"));
            Assert.Contains(log, x => Method(x) == "session/cancel" && x.GetProperty("params").GetProperty("sessionId").GetString() == "session-1");
            Assert.Contains(log, x => x.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() == "permission-1" && x.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString() == "allow-board");
        }
        finally
        {
            // Windows can briefly retain the fixture's working-directory handle after Node exits.
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    Directory.Delete(directory, true);
                    break;
                }
                catch (IOException) when (attempt < 10)
                {
                    await Task.Delay(100);
                }
            }
        }
    }

    [Fact]
    public void CreditsSettingIsRejected()
    {
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{\"useG1Credits\":true}");
            Assert.Throws<InvalidOperationException>(() => AntigravityConversationClient.CheckSubscriptionSettings(path));
            File.WriteAllText(path, "{\"useG1Credits\":false}");
            AntigravityConversationClient.CheckSubscriptionSettings(path);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("mcp_multiterminal_register_terminal", "{}", "", true)]
    [InlineData("mcp_multiterminal_register_terminal", "{\"name\":\"someone-else\"}", "", false)]
    [InlineData("mcp_multiterminal_register_terminal", "{\"docId\":\"other-conversation\"}", "", false)]
    [InlineData("mcp_multiterminal_get_task_detail", "{\"taskId\":\"task-1\"}", "", true)]
    [InlineData("mcp_multiterminal_get_task_detail", "{\"taskId\":\"task-2\"}", "", true)]
    [InlineData("mcp_multiterminal_get_task_detail", "{}", "", true)]
    [InlineData("mcp_multiterminal_get_project", "{\"projectId\":\"project-1\"}", "", true)]
    [InlineData("mcp_multiterminal_get_project", "{\"projectId\":\"project-2\"}", "", true)]
    [InlineData("mcp_multiterminal_get_messages", "{\"terminalId\":\"terminal-1\"}", "", true)]
    [InlineData("mcp_multiterminal_get_messages", "{\"terminalId\":\"other-terminal\"}", "", false)]
    [InlineData("mcp_multiterminal_get_my_active_task", "{\"agentName\":\"agent-1\"}", "", true)]
    [InlineData("mcp_multiterminal_get_my_active_task", "{\"agentName\":\"other-agent\"}", "", true)]
    [InlineData("mcp_multiterminal_get_my_active_task", "{\"agentName\":\"agent-1\",\"projectId\":\"all\"}", "", true)]
    [InlineData("mcp_multiterminal_get_team_roster", "{}", "", true)]
    [InlineData("mcp_multiterminal_get_team_roster", "{\"projectPath\":\"other-project\"}", "", true)]
    [InlineData("mcp_multiterminal_search_session_memory", "{\"query\":\"context\"}", "", true)]
    [InlineData("mcp_multiterminal_create_quick_task", "{}", "", true)]
    [InlineData("mcp_multiterminal_read_project_public_page", "{\"path\":\"/\"}", "", false)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"execute_browser_script\",\"Arguments\":{}}", "", false)]
    [InlineData("mcp_project_local_tools_reviewed_project_skill", "{}", "ai-tools", true)]
    [InlineData("mcp_project_local_tools_reviewed_project_skill", "{}", "", false)]
    [InlineData("mcp_project_local_tools_clarion_reference_catalog", "{}", "clarion-assistant", true)]
    [InlineData("mcp_project_local_tools_clarion_reference_catalog", "{}", "ai-tools", false)]
    [InlineData("mcp_project_local_tools_clarion_query_docs", "{\"query\":\"Split\"}", "clarion-assistant", true)]
    [InlineData("mcp_project_local_tools_clarion_query_docs", "{\"query\":\"Split\"}", "ai-tools", false)]
    [InlineData("mcp_project-local-tools_clarion_query_docs", "{\"query\":\"Split\"}", "clarion-assistant", true)]
    [InlineData("mcp_project-local-tools_clarion_query_docs", "{\"query\":\"Split\"}", "ai-tools", false)]
    [InlineData("mcp_project_local_tools_clarion_find_symbols", "{\"symbol\":\"BrowseClass\"}", "clarion-assistant", true)]
    [InlineData("mcp_project_local_tools_clarion_app_info", "{}", "clarion-assistant", true)]
    [InlineData("mcp_project_local_tools_clarion_list_procedures", "{}", "clarion-assistant", true)]
    [InlineData("mcp_project_local_tools_clarion_inspect_app", "{\"operation\":\"get_procedure_details\"}", "clarion-assistant", true)]
    [InlineData("mcp_project-local-tools_clarion_run_project_tool", "{\"operation\":\"build_solution\"}", "clarion-assistant", true)]
    [InlineData("mcp_project-local-tools_clarion_run_project_tool", "{\"operation\":\"run_command\"}", "clarion-assistant", false)]
    [InlineData("mcp_project-local-tools_clarion_run_project_tool", "{\"operation\":\"build_app\"}", "ai-tools", false)]
    [InlineData("mcp_project_local_tools_clarion_app_info", "{}", "ai-tools", false)]
    [InlineData("mcp_project_local_tools_clarion_build_app", "{}", "clarion-assistant", false)]
    [InlineData("mcp_multiterminal_update_task_summary", "{\"taskId\":\"task-1\"}", "", true)]
    [InlineData("mcp_other_register_terminal", "{}", "", false)]
    [InlineData("run_command", "{}", "", false)]
    [InlineData("mcp_multiterminal_register_terminal", "[]", "", false)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"register_terminal\",\"Arguments\":{}}", "", true)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"get_task_detail\",\"Arguments\":{\"taskId\":\"task-1\"}}", "", true)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"get_task_detail\",\"Arguments\":{\"taskId\":\"other-task\"}}", "", true)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"another-server\",\"ToolName\":\"register_terminal\",\"Arguments\":{}}", "", false)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"register_terminal\"}", "", false)]
    [InlineData("mcp_multiterminal_list_tasks", "{}", "", true)]
    [InlineData("mcp_multiterminal_list_tasks", "{\"projectId\":\"project-1\"}", "", true)]
    [InlineData("mcp_multiterminal_list_tasks", "{\"projectId\":\"all\"}", "", true)]
    [InlineData("mcp_multiterminal_list_tasks", "{\"projectId\":\"foreign\"}", "", true)]
    [InlineData("mcp_multiterminal_list_tasks", "{\"projectId\":null}", "", true)]
    [InlineData("mcp_multiterminal_query_knowledge", "{\"query\":\"website\"}", "", true)]
    [InlineData("mcp_multiterminal_query_knowledge", "{\"projectId\":\"project-1\",\"query\":\"website\"}", "", true)]
    [InlineData("mcp_multiterminal_query_knowledge", "{\"projectId\":\"other\",\"query\":\"website\"}", "", true)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"query_knowledge\",\"Arguments\":{\"query\":\"website\"}}", "", true)]
    [InlineData("mcp_multiterminal_get_my_pickable_tasks", "{\"agentName\":\"agent-1\"}", "", true)]
    [InlineData("mcp_multiterminal_get_active_worktree", "{\"agentName\":\"other-agent\"}", "", true)]
    [InlineData("mcp_multiterminal_project_intelligence_status", "{\"projectId\":\"project-1\"}", "", true)]
    [InlineData("mcp_multiterminal_project_intelligence_status", "{}", "", true)]
    [InlineData("mcp_multiterminal_delete_task", "{\"taskId\":\"task-1\"}", "", false)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"list_tasks\",\"Arguments\":{\"projectId\":\"project-1\"}}", "", true)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"multiterminal\",\"ToolName\":\"list_tasks\",\"Arguments\":{\"projectId\":\"all\"}}", "", true)]
    [InlineData("call_mcp_tool", "{\"ServerName\":\"other\",\"ToolName\":\"list_tasks\",\"Arguments\":{}}", "", false)]
    public void AutomaticHelperPermissionUsesServerScopedToolContract(
        string name, string input, string enabled, bool allowed)
    {
        using var body = JsonDocument.Parse(input);
        var request = JsonSerializer.SerializeToElement(new
        {
            toolCall = new { name, title = "MCP Tool register_terminal", rawInput = body.RootElement },
            options = new[]
            {
                new { kind = "allow_always", optionId = "persistent" },
                new { kind = "allow_once", optionId = "call-allow" },
                new { kind = "reject_once", optionId = "call-decline" }
            }
        });
        var policy = AntigravityHelperPermissions.LoadManagedTools(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "mcp", "managed-scoped-tools.json")));
        Assert.Equal(allowed ? "call-allow" : null, AntigravityHelperPermissions.ApprovalOption(
            request, "conversation-1", "agent-1", "terminal-1", "project-1", "task-1", [enabled], out _, managedTools: policy.Tools));
    }

    [Theory]
    [InlineData("get_task_detail", "{\"taskId\":\"neighbor\"}", true, false, true)]
    [InlineData("get_task_reports", "{\"taskId\":\"foreign\"}", true, false, true)]
    [InlineData("update_task_summary", "{\"taskId\":\"task-1\"}", true, false, true)]
    [InlineData("update_task_summary", "{\"taskId\":\"task-1\",\"updatedBy\":\"another\"}", true, false, true)]
    [InlineData("update_task_continuation", "{\"taskId\":\"task-1\",\"updatedBy\":\"agent-1\"}", true, false, true)]
    [InlineData("update_task_plan", "{\"taskId\":\"task-1\"}", false, false, true)]
    [InlineData("update_task_checklist", "{\"taskId\":\"neighbor\"}", true, false, true)]
    [InlineData("update_task_status", "{\"taskId\":\"task-1\",\"status\":\"done\",\"requirementsVerified\":true}", true, false, true)]
    [InlineData("update_task_status", "{\"taskId\":\"task-1\",\"status\":\"done\",\"requirementsVerified\":true,\"expectedUpdatedAt\":\"2026-12-11T08:00:00Z\"}", true, false, true)]
    [InlineData("get_delegation", "{\"conversationId\":\"62f58121bb0a448c9475111c44167449\"}", false, false, true)]
    [InlineData("delegate_task", "{\"taskId\":\"neighbor\"}", false, false, false)]
    [InlineData("delegate_task", "{\"taskId\":\"neighbor\"}", false, true, true)]
    [InlineData("delegate_task", "{\"taskId\":\"foreign\"}", true, true, false)]
    public void BoardPermissionDelegatesScopedChecksToTheManagedServer(
        string method, string input, bool ownsTask, bool canDelegate, bool allowed)
    {
        using var body = JsonDocument.Parse(input);
        var request = JsonSerializer.SerializeToElement(new
        {
            toolCall = new { name = "mcp_multiterminal_" + method, rawInput = body.RootElement },
            options = new[] { new { kind = "allow_once", optionId = "allow" } }
        });
        var policy = AntigravityHelperPermissions.LoadManagedTools(Path.GetFullPath(Path.Combine(
            AppContext.BaseDirectory, "..", "..", "..", "..", "mcp", "managed-scoped-tools.json")));
        Assert.Equal(allowed ? "allow" : null, AntigravityHelperPermissions.ApprovalOption(
            request, "conversation-1", "agent-1", "terminal-1", "project-1", "task-1", [], out _,
            id => id is "task-1" or "neighbor" ? "project-1" : "project-2", ownsTask, canDelegate, policy.Tools));
    }

    [Fact]
    public void ManagedToolPolicyRejectsMalformedAndDuplicateNames()
    {
        Assert.Throws<InvalidDataException>(() => AntigravityHelperPermissions.ParseManagedTools("{\"version\":1,\"tools\":[]}"));
        Assert.Throws<InvalidDataException>(() => AntigravityHelperPermissions.ParseManagedTools("{\"version\":1,\"tools\":[\"list_tasks\",\"list_tasks\"]}"));
        Assert.Throws<InvalidDataException>(() => AntigravityHelperPermissions.ParseManagedTools("{\"version\":1,\"tools\":[\"Bad Name\"]}"));
        var policy = AntigravityHelperPermissions.ParseManagedTools("{\"version\":1,\"tools\":[\"list_tasks\"]}");
        Assert.Contains("list_tasks", policy.Tools);
    }

    [Fact]
    public void AutomaticHelperPermissionLeavesPersistentOnlyOptionsForReview()
    {
        using var body = JsonDocument.Parse("""
            {
              "toolCall": {"name":"mcp_multiterminal_register_terminal","rawInput":{}},
              "options":[{"kind":"allow_always","optionId":"always"}]
            }
            """);
        Assert.Null(AntigravityHelperPermissions.ApprovalOption(
            body.RootElement, "conversation-1", "agent-1", "terminal-1", "project-1", "task-1", [], out _));
    }

    [Fact]
    public void ConfiguredWebsiteReadAndOwnRegistrationWorkWithoutAnAssignedCard()
    {
        static JsonElement Request(string name) => JsonSerializer.SerializeToElement(new
        {
            toolCall = new { name, rawInput = new { path = "/sitemap.xml" } },
            options = new[] { new { kind = "allow_once", optionId = "allow" } }
        });
        const string setting = "MULTITERMINAL_PUBLIC_WEBSITE_PROJECT";
        string previous = Environment.GetEnvironmentVariable(setting);
        try
        {
            Environment.SetEnvironmentVariable(setting, null);
            Assert.Null(AntigravityHelperPermissions.ApprovalOption(
                Request("mcp_multiterminal_read_project_public_page"), "conversation", "agent", "terminal", "sample-website", null, [], out _));
            Environment.SetEnvironmentVariable(setting, "sample-website");
            Assert.Equal("allow", AntigravityHelperPermissions.ApprovalOption(
                Request("mcp_multiterminal_read_project_public_page"), "conversation", "agent", "terminal", "sample-website", null, [], out _));
            Assert.Equal("allow", AntigravityHelperPermissions.ApprovalOption(
                Request("mcp_multiterminal_register_terminal"), "conversation", "agent", "terminal", "sample-website", null, [], out _));
            Assert.Null(AntigravityHelperPermissions.ApprovalOption(
                Request("mcp_multiterminal_get_task_detail"), "conversation", "agent", "terminal", "sample-website", null, [], out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(setting, previous);
        }
    }

    [Theory]
    [InlineData("end_turn", 4, 4, false, true)]
    [InlineData("cancelled", 4, 4, false, true)]
    [InlineData("end_turn", 4, 9, false, false)]
    [InlineData("end_turn", null, 4, false, false)]
    [InlineData("cancelled", 4, 4, true, false)]
    [InlineData("max_tokens", 4, 4, false, false)]
    public void UnattendedContinuationRequiresAnUnansweredDenial(
        string stopReason, int? deniedAt, int assistantLength, bool stopping, bool shouldContinue)
    {
        Assert.Equal(shouldContinue, AntigravityHelperPermissions.ShouldContinue(stopReason, deniedAt, assistantLength, stopping));
    }

    [Fact]
    public void UnattendedDenialSelectsOnlyThePerCallDenial()
    {
        using var request = JsonDocument.Parse("""
            {"options":[{"kind":"allow_once","optionId":"allow"},{"kind":"reject_always","optionId":"never"},
                        {"kind":"reject_once","optionId":"denied"}]}
            """);
        var result = JsonSerializer.SerializeToElement(AntigravityHelperPermissions.Deny(request.RootElement));
        Assert.Equal("denied", result.GetProperty("outcome").GetProperty("optionId").GetString());
    }

    private static JsonElement[] ReadLog(string directory) => File.ReadAllLines(Path.Combine(directory, "messages.jsonl"))
        .Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToArray();

    private static string Method(JsonElement item) => item.TryGetProperty("method", out var method) ? method.GetString() : null;

    private const string AgentScript = """
const fs = require('fs');
const readline = require('readline');
let model = 'gemini-a', effort = 'low', promptId;
const options = () => [
  { id:'model', category:'model', type:'select', currentValue:model, options:[{name:'Group', options:[{value:'gemini-a',name:'Gemini A'}, {value:'claude-b',name:'Claude B'}]}] },
  { id:'effort', category:'thought_level', type:'select', currentValue:effort, options:[{value:'low',name:'Low'}, {value:'high',name:'High'}] }
];
const send = msg => process.stdout.write(JSON.stringify(msg) + '\n');
const reply = (id, result) => send({jsonrpc:'2.0',id,result});
readline.createInterface({input:process.stdin}).on('line', line => {
  fs.appendFileSync('messages.jsonl', line + '\n');
  const m = JSON.parse(line), p = m.params || {};
  switch (m.method) {
    case 'initialize': return reply(m.id, {protocolVersion:1, agentCapabilities:{sessionCapabilities:{systemPrompt:{},resume:{},list:{}}}});
    case 'session/new':
      send({jsonrpc:'2.0',method:'session/update',params:{sessionId:'other-session',update:{sessionUpdate:'available_commands_update',availableCommands:[{name:'wrong',description:'Another session'}]}}});
      send({jsonrpc:'2.0',method:'session/update',params:{sessionId:'session-1',update:{sessionUpdate:'available_commands_update',availableCommands:[{name:'plan',description:'Make a plan',input:{hint:'task to plan'}}]}}});
      return reply(m.id, {sessionId:'session-1', configOptions:options()});
    case 'session/resume': return reply(m.id, {sessionId:p.sessionId, configOptions:options()});
    case 'session/set_config_option':
      if (p.configId === 'model') model = p.value; else effort = p.value;
      return reply(m.id, {configOptions:options()});
    case 'session/list': return reply(m.id, {sessions:[{sessionId:'session-1',cwd:'/' + p.cwd.replaceAll('\\','/'),title:'Test'}, {sessionId:'other',cwd:p.cwd + '-other'}]});
    case 'session/prompt':
      promptId = m.id;
      send({jsonrpc:'2.0',method:'session/update',params:{sessionId:'session-1',update:{sessionUpdate:'available_commands_update',availableCommands:[{name:'review',description:'Review the work'},{name:'bad command',description:'Invalid name'}]}}});
      send({jsonrpc:'2.0',method:'session/update',params:{sessionId:'other',update:{sessionUpdate:'agent_message_chunk',content:{type:'text',text:'wrong'}}}});
      for (const text of ['first','second']) send({jsonrpc:'2.0',method:'session/update',params:{sessionId:'session-1',update:{sessionUpdate:'agent_message_chunk',content:{type:'text',text}}}});
      return send({jsonrpc:'2.0',id:'permission-1',method:'session/request_permission',params:{sessionId:'session-1',toolCall:{toolCallId:'tool-1',name:'call_mcp_tool',rawInput:{ServerName:'multiterminal',ToolName:'list_tasks',Arguments:{projectId:'project-1'}}},options:[{kind:'allow_once',optionId:'allow-board'}]}});
    default:
      if (m.id === 'permission-1') reply(promptId, {stopReason:'end_turn'});
  }
});
""";
}
