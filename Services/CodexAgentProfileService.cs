using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Services
{
    public sealed class ProfileGuide
    {
        [JsonPropertyName("useFor")]
        public string UseFor { get; set; }
        [JsonPropertyName("result")]
        public string Result { get; set; }
        [JsonPropertyName("budget")]
        public string Budget { get; set; }
        [JsonPropertyName("agentType")]
        public string AgentType { get; set; }
    }

    public sealed class CodexAgentRole
    {
        public string Name { get; set; }
        public string ProfileId { get; set; }
        public string DisplayName { get; set; }
        public string Role { get; set; }
        public string Model { get; set; }
        public string Effort { get; set; }
        public string Description { get; set; }
        public string ConfigPath { get; set; }
    }

    public static class CodexAgentProfileService
    {
        public static string AgentName(string id)
        {
            string safe = Regex.Replace((id ?? "agent").ToLowerInvariant(), "[^a-z0-9_]", "_");
            if (safe.Length > 32) safe = safe.Substring(0, 32);
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id ?? "agent"))).Substring(0, 8).ToLowerInvariant();
            return "mt_" + safe + "_" + hash;
        }

        public static ProfileGuide Guide(TeamMemberProfile profile)
        {
            string role = (profile.Role ?? "").ToLowerInvariant();
            string model = ProfileModel(profile);
            return new ProfileGuide
            {
                UseFor = profile.Id == "Rex" ? "Substantive reverse engineering, binary and firmware analysis, algorithm and protocol recovery, and decompilation. Use Scout for simple evidence retrieval; use Sol for complex interpretation when justified." : profile.Bio ?? profile.Role ?? "General project assistance.",
                Result = role.Contains("writer") || role.Contains("documentation") || role.Contains("summar") ? "A clear draft or concise summary with source references."
                    : role.Contains("review") || role.Contains("verification") || role.Contains("qa") ? "Prioritized findings with evidence and validation steps."
                    : role.Contains("research") || role.Contains("analyst") || role.Contains("scout") ? "A concise evidence summary with exact source references."
                    : profile.IsTeamLead ? "A scoped plan, coordinated steps and a verified result."
                    : "A focused change, relevant checks and remaining risks.",
                Budget = AiModelService.GetRuntimeProvider(profile) == "antigravity" ? "Antigravity client"
                    : model.Contains("luna", StringComparison.OrdinalIgnoreCase) ? "Economy - focused work"
                    : model.Contains("terra", StringComparison.OrdinalIgnoreCase) ? "Efficient - bounded specialist work"
                    : model.Contains("astra", StringComparison.OrdinalIgnoreCase) ? "Deep - hardest work"
                    : AiModelService.IsClaudeModel(model) ? "Claude client" : "Balanced - complex work",
                AgentType = AiModelService.GetRuntimeProvider(profile) != "codex" ? null : AgentName(profile.Id)
            };
        }

        private static string ProfileModel(TeamMemberProfile profile) =>
            string.IsNullOrWhiteSpace(profile.PreferredModel)
                ? (profile.IsTeamLead ? "gpt-6.2-sol" : "gpt-6.1-terra")
                : profile.PreferredModel;

        public static bool Recommended(TeamMemberProfile profile, string projectName)
        {
            string project = (projectName ?? "").ToLowerInvariant();
            if (profile.Id == "Scout" || profile.Id == "Visual" || profile.Id == "Writer" || profile.Id == "Coder" || profile.Id == "Rex") return true;
            if (project.Contains("palmwood")) return profile.Id.StartsWith("Palmwood", StringComparison.OrdinalIgnoreCase);
            // Recommend installed roles whose responsibilities apply to the project.
            string[] ids = project.Contains("profit") ? new[] { "Morgan", "Rowan", "Pascal", "Quinn" }
                : project.Contains("buns") ? new[] { "Morgan", "Pascal", "Rowan", "Bob", "Quinn" }
                : project.Contains("f150") || project.Contains("f-150") ? new[] { "Codex" }
                : project.Contains("inspec") || project.Contains("occulink") ? new[] { "Diana", "Alice", "Bob", "Eve" }
                : new[] { "Codex", "Alice", "Bob", "Charlie" };
            return ids.Contains(profile.Id);
        }

        // JSON quoting is not a general TOML encoder (notably for Unicode surrogate pairs).
        private static string Quote(string value)
        {
            var result = new StringBuilder("\"");
            foreach (char character in value ?? "")
            {
                if (character == '\\') result.Append("\\\\");
                else if (character == '"') result.Append("\\\"");
                else if (character == '\n') result.Append("\\n");
                else if (character == '\r') result.Append("\\r");
                else if (character == '\t') result.Append("\\t");
                else if (character < 32) result.Append("\\u" + ((int)character).ToString("X4"));
                else result.Append(character);
            }
            return result.Append('"').ToString();
        }

        public static List<CodexAgentRole> Export(IEnumerable<TeamMemberProfile> profiles, string sessionId, string root = null)
        {
            if (!Guid.TryParseExact(sessionId, "N", out _)) throw new ArgumentException("Invalid conversation identity.");
            var selected = profiles.Where(profile => !string.IsNullOrWhiteSpace(profile.Id) && AiModelService.GetRuntimeProvider(profile) == "codex").OrderBy(profile => profile.Id, StringComparer.Ordinal).ToList();
            // Include shared instructions in the snapshot identity so existing conversations can reconnect after a policy update.
            string digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(selected)
                + CodexPromptService.DevelopmentGuidance + "\n\n" + CodexPromptService.TaskCleanupGuidance))).Substring(0, 20);
            string directory = Path.Combine(root ?? Path.Combine(CodexEdition.LocalRoot, "AgentProfiles"), sessionId, digest);
            Directory.CreateDirectory(directory);
            var roles = new List<CodexAgentRole>();
            foreach (var profile in selected)
            {
                string model = ProfileModel(profile);
                string effort = AiModelService.NormalizeEffort(profile.PreferredReasoningEffort) ?? "medium";
                var known = AiModelService.GetCodexModels().FirstOrDefault(choice => choice.Id == model);
                if (known != null && known.ReasoningEfforts.Length > 0 && !known.ReasoningEfforts.Contains(effort))
                    throw new InvalidOperationException($"Profile {profile.Id}: {model} does not support {effort} effort.");
                var role = new CodexAgentRole { Name = AgentName(profile.Id), ProfileId = profile.Id, DisplayName = profile.DisplayName ?? profile.Id, Role = profile.Role,
                    Model = model, Effort = effort, Description = (profile.Role ?? profile.Id) + ". " + Guide(profile).UseFor };
                role.Description = role.Description.Substring(0, Math.Min(180, role.Description.Length)) + " Model " + model + ", effort " + effort + ".";
                role.ConfigPath = Path.Combine(directory, role.Name + ".toml");
                string instructions = AiModelService.BuildProfileInstructions(profile)
                    + "\n\nYou are a bounded native helper. Use native coordination to report to the parent. Do not register, rename, impersonate or consume the parent terminal's identity or inbox. A role does not grant additional permissions. Reuse the lead-supplied preflight and bounded context. Escalate ambiguity or repeated failures instead of widening the assignment. Do not delegate further unless explicitly assigned. Preserve the parent's current project scope."
                    + "\n\n" + CodexPromptService.DevelopmentGuidance
                    + "\n\n" + CodexPromptService.TaskCleanupGuidance;
                string content = "name = " + Quote(role.Name) + "\ndescription = " + Quote(role.Description) + "\nmodel = " + Quote(model) + "\nmodel_reasoning_effort = " + Quote(effort) + "\ndeveloper_instructions = " + Quote(instructions) + "\n";
                if (!File.Exists(role.ConfigPath)) File.WriteAllText(role.ConfigPath, content, new UTF8Encoding(false));
                else if (File.ReadAllText(role.ConfigPath) != content) throw new IOException("An existing helper profile snapshot changed unexpectedly.");
                roles.Add(role);
            }
            return roles;
        }
    }
}
