using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using static MultiTerminal.Conversation.AntigravityConversationClient;

namespace MultiTerminal.Conversation
{
    internal static class AntigravityHelperPermissions
    {
        internal static (string Snapshot, HashSet<string> Tools) LoadManagedTools(string path)
        {
            return ParseManagedTools(File.ReadAllText(path));
        }

        internal static (string Snapshot, HashSet<string> Tools) ParseManagedTools(string snapshot)
        {
            using var document = JsonDocument.Parse(snapshot);
            var root = document.RootElement;
            if (root.GetProperty("version").GetInt32() != 1 || root.GetProperty("tools").ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("The managed tool policy is invalid.");
            var tools = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in root.GetProperty("tools").EnumerateArray())
            {
                string name = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                if (name == null || !Regex.IsMatch(name, "^[a-z][a-z0-9_]*$") || !tools.Add(name))
                    throw new InvalidDataException("The managed tool policy contains an invalid or duplicate name.");
            }
            if (tools.Count == 0) throw new InvalidDataException("The managed tool policy is empty.");
            return (snapshot, tools);
        }

        // Trust the structured MCP name from ACP and bind arguments to the managed launch.
        // Display titles and model-supplied summaries cannot identify a trusted tool.
        internal static string ApprovalOption(JsonElement request, string conversation, string identity, string terminal,
            string project, string task, IEnumerable<string> enabledProjectTools, out string tool,
            Func<string, string> taskProject = null, bool ownsTask = false, bool canDelegate = false,
            IReadOnlySet<string> managedTools = null)
        {
            tool = null;
            if (string.IsNullOrEmpty(project) || string.IsNullOrEmpty(identity)) return null;
            var call = Property(request, "toolCall");
            var input = Property(call, "rawInput");
            const string broker = "multiterminal";
            const string brokerPrefix = "mcp_multiterminal_";
            const string projectToolPrefix = "mcp_project_local_tools_";
            const string nativeProjectToolPrefix = "mcp_project-local-tools_";
            string name = Text(call, "name");
            (string server, string method) = name switch
            {
                "call_mcp_tool" => (Text(input, "ServerName"), Text(input, "ToolName")),
                _ when name?.StartsWith(brokerPrefix, StringComparison.Ordinal) == true => (broker, name[brokerPrefix.Length..]),
                _ when name?.StartsWith(projectToolPrefix, StringComparison.Ordinal) == true =>
                    (AntigravityProjectTools.Name, name[projectToolPrefix.Length..]),
                _ when name?.StartsWith(nativeProjectToolPrefix, StringComparison.Ordinal) == true =>
                    (AntigravityProjectTools.Name, name[nativeProjectToolPrefix.Length..]),
                _ => (null, null)
            };
            if (name == "call_mcp_tool") input = Property(input, "Arguments");
            if (input.ValueKind != JsonValueKind.Object) return null;

            bool OwnAgent() => Matches(input, "agentName", identity);
            bool OwnProject(bool optional = false) => Matches(input, "projectId", project, optional);
            bool allowed = (server, method) switch
            {
                (broker, "register_terminal") => Matches(input, "name", identity, optional: true)
                    && Matches(input, "docId", conversation, optional: true),
                // The matching server enforces the same immutable session policy and project scope.
                (broker, _) when managedTools?.Contains(method) == true => true,
                (broker, "run_project_command") => Text(input, "shell") is "cmd" or "dotnet"
                    && Text(input, "script") is { Length: > 0 and <= 10000 }
                    && input.EnumerateObject().All(property => property.Name is "shell" or "script"),
                (broker, "get_my_active_task" or "get_my_pickable_tasks" or "get_active_worktree") =>
                    OwnAgent() && OwnProject(optional: true),
                (broker, "get_messages") => Matches(input, "terminalId", terminal, optional: true)
                    || Matches(input, "terminalId", identity),
                // The delegation endpoints authenticate the caller and check project, parent and task ownership.
                (broker, "get_delegation") => Guid.TryParseExact(Text(input, "conversationId"), "N", out _),
                (broker, "delegate_task") => canDelegate && Text(input, "taskId") is { Length: > 0 } child
                    && child != task && project == taskProject?.Invoke(child),
                // The MCP handler also requires the registered Website scope and validates every path.
                (broker, "read_project_public_page") => Environment.GetEnvironmentVariable("MULTITERMINAL_PUBLIC_WEBSITE_PROJECT") is { Length: > 0 } websiteProject && project == websiteProject,
                (AntigravityProjectTools.Name, "clarion_reference_catalog" or "clarion_query_docs"
                    or "clarion_project_profiles" or "clarion_project_context" or "clarion_app_info"
                    or "clarion_list_procedures" or "clarion_inspect_app" or "clarion_find_symbols") =>
                    enabledProjectTools?.Contains("clarion-assistant", StringComparer.OrdinalIgnoreCase) == true,
                (AntigravityProjectTools.Name, "clarion_run_project_tool") =>
                    enabledProjectTools?.Contains("clarion-assistant", StringComparer.OrdinalIgnoreCase) == true
                    && Text(input, "operation") is "build_solution" or "build_app",
                (AntigravityProjectTools.Name, "reviewed_project_skill") =>
                    enabledProjectTools?.Contains("ai-tools", StringComparer.OrdinalIgnoreCase) == true,
                _ => false
            };
            if (!allowed) return null;
            tool = method;
            return OneTimeOption(request, "allow_once");
        }

        private static bool Matches(JsonElement input, string field, string expected, bool optional = false)
        {
            var value = Property(input, field);
            return value.ValueKind == JsonValueKind.Undefined ? optional
                : !string.IsNullOrEmpty(expected) && string.Equals(Text(input, field)?.Trim(), expected, StringComparison.Ordinal);
        }

        internal static object Select(string option) => new { outcome = new { outcome = "selected", optionId = option } };

        internal static string OneTimeOption(JsonElement request, string kind) => Items(Property(request, "options"))
            .Where(option => Text(option, "kind") == kind)
            .Select(option => Text(option, "optionId"))
            .FirstOrDefault(id => !string.IsNullOrWhiteSpace(id));

        internal static string UserAutomaticOption(JsonElement request, bool enabled) =>
            enabled ? OneTimeOption(request, "allow_once") : null;

        internal static object Deny(JsonElement request)
        {
            string option = OneTimeOption(request, "reject_once");
            return option == null ? CancelledOutcome() : Select(option);
        }

        internal static bool ShouldContinue(string stopReason, int? deniedAt, int assistantLength, bool stopping) =>
            !stopping && (stopReason is "end_turn" or "cancelled") && deniedAt == assistantLength;
    }
}
