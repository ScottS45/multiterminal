using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using MultiTerminal.Conversation;

namespace MultiTerminal.Services
{
    public sealed record AntigravityApprovalAuditEntry(DateTimeOffset TimestampUtc, string ProjectId,
        string ConversationId, string Agent, string Tool, string Source, string Decision);

    public static class AntigravityApprovalAudit
    {
        private const int MaxEntries = 5000;
        private static readonly object Sync = new();
        private static string AuditPath => Path.Combine(CodexEdition.RoamingRoot, "MultiTerminal", "antigravity-approvals.jsonl");

        internal static bool TryRecord(JsonElement request, string project, string conversation, string agent, string source) =>
            TryRecordAt(AuditPath, request, project, conversation, agent, source);

        internal static bool TryRecordAt(string path, JsonElement request, string project, string conversation, string agent, string source)
        {
            var call = AntigravityConversationClient.Property(request, "toolCall");
            string name = AntigravityConversationClient.Text(call, "name");
            if (name == "call_mcp_tool")
            {
                string method = AntigravityConversationClient.Text(AntigravityConversationClient.Property(call, "rawInput"), "ToolName");
                if (method != null && Regex.IsMatch(method, "^[a-z][a-z0-9_]{0,79}$")) name = "mcp_" + method;
            }
            // Only structured tool identifiers are retained; titles and raw input can contain commands or secrets.
            string tool = name != null && Regex.IsMatch(name, "^(?:mcp_[A-Za-z0-9_-]{1,100}|call_mcp_tool|read_file|write_file|edit_file|run_command|execute_command)$")
                ? name : "other";
            var entry = new AntigravityApprovalAuditEntry(DateTimeOffset.UtcNow, project, conversation, agent, tool, source, "allow_once");
            lock (Sync)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    var lines = File.Exists(path) ? File.ReadLines(path).TakeLast(MaxEntries - 1).ToList() : new List<string>();
                    lines.Add(JsonSerializer.Serialize(entry));
                    string temporary = path + ".tmp";
                    File.WriteAllLines(temporary, lines);
                    File.Move(temporary, path, true);
                    return true;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    System.Diagnostics.Debug.WriteLine("[MultiTerminal] Could not save Antigravity approval audit: " + error.GetType().Name);
                    return false;
                }
            }
        }

        public static IReadOnlyList<AntigravityApprovalAuditEntry> ReadRecent()
        {
            lock (Sync)
            {
                if (!File.Exists(AuditPath)) return Array.Empty<AntigravityApprovalAuditEntry>();
                return File.ReadLines(AuditPath).TakeLast(MaxEntries)
                    .Select(line => JsonSerializer.Deserialize<AntigravityApprovalAuditEntry>(line))
                    .Where(entry => entry != null).Reverse().ToArray();
            }
        }
    }
}
