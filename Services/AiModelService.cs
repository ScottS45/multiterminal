using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Services
{
    public static class AiModelService
    {
        public static string GetRuntimeProvider(TeamMemberProfile profile)
        {
            var value = profile?.RuntimeProvider?.Trim().ToLowerInvariant();
            if (value == "local" && MultiTerminal.Conversation.ManagedDelegationPolicy.IsLocalProfile(profile.Id)) return value;
            if (value == "codex" || value == "claude-code" || value == "antigravity") return value;
            if (!string.IsNullOrEmpty(value)) throw new ArgumentException("Unsupported runtime provider: " + value);
            return IsClaudeModel(profile?.PreferredModel) ? "claude-code" : "codex";
        }

        public static string ProfileEffort(TeamMemberProfile profile, string value) =>
            GetRuntimeProvider(profile) == "antigravity" ? (string.IsNullOrWhiteSpace(value) ? null : value) : NormalizeEffort(value);

        // Specialist profiles supply launch defaults for the coding clients.
        internal static bool AllowsConversationRuntime(TeamMemberProfile profile, string provider) =>
            profile == null || (GetRuntimeProvider(profile) == "local"
                ? provider == "local"
                : provider is "codex" or "claude-code" or "antigravity");

        internal static string PreferredConversationModel(TeamMemberProfile profile, string provider)
        {
            string model = profile?.PreferredModel;
            return provider switch
            {
                "codex" when GetRuntimeProvider(profile) != "antigravity" && !IsClaudeModel(model) => model,
                "claude-code" when GetRuntimeProvider(profile) != "antigravity" && IsClaudeModel(model) => model,
                "antigravity" when GetRuntimeProvider(profile) == provider => model,
                "local" when GetRuntimeProvider(profile) == provider => model,
                _ => null
            };
        }

        public static string BuildProfileInstructions(TeamMemberProfile profile)
        {
            if (profile == null) return null;
            var parts = new List<string>
            {
                "Profile: " + (profile.DisplayName ?? profile.Id),
                "Role: " + profile.Role,
                "Specialist skills: " + string.Join(", ", profile.GetSkills()),
                "Interests and areas of focus: " + string.Join(", ", profile.GetInterests())
            };
            if (!string.IsNullOrWhiteSpace(profile.Bio)) parts.Add(profile.Bio);
            if (!string.IsNullOrWhiteSpace(profile.AgentInstructions)) parts.Add(profile.AgentInstructions);
            return string.Join("\n", parts);
        }

        public sealed class ModelChoice
        {
            [JsonPropertyName("id")]
            public string Id { get; set; }

            [JsonPropertyName("displayName")]
            public string DisplayName { get; set; }

            [JsonPropertyName("reasoningEfforts")]
            public string[] ReasoningEfforts { get; set; }
        }

        public static List<ModelChoice> GetCodexModels()
        {
            string home = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (string.IsNullOrWhiteSpace(home))
                home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "models_cache.json")));
                return document.RootElement.GetProperty("models").EnumerateArray()
                    .Where(model => !model.TryGetProperty("visibility", out var visibility) || visibility.GetString() == "list")
                    .Select(model => new ModelChoice
                    {
                        Id = model.GetProperty("slug").GetString(),
                        DisplayName = model.TryGetProperty("display_name", out var name) ? name.GetString() : model.GetProperty("slug").GetString(),
                        ReasoningEfforts = model.TryGetProperty("supported_reasoning_levels", out var levels)
                            ? levels.EnumerateArray().Select(level => level.GetProperty("effort").GetString()).ToArray()
                            : Array.Empty<string>()
                    })
                    .Where(model => !string.IsNullOrWhiteSpace(model.Id))
                    .ToList();
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is JsonException || error is KeyNotFoundException || error is InvalidOperationException)
            {
                // A missing/offline catalog must not replace an existing saved model.
                return new List<ModelChoice>();
            }
        }

        public static string ApplyToCommand(string command, string provider, string preferredModel, string instructions = null, string preferredReasoningEffort = null)
        {
            if (string.IsNullOrEmpty(command) || string.IsNullOrEmpty(provider)) return command;

            bool isCodex = string.Equals(provider, "Codex", StringComparison.OrdinalIgnoreCase);
            bool isClaude = string.Equals(provider, "Claude Code", StringComparison.OrdinalIgnoreCase);
            if (!isCodex && !isClaude) return command;

            string model = preferredModel?.Trim();
            bool claudeModel = IsClaudeModel(model);
            if (isCodex && (string.IsNullOrEmpty(model) || claudeModel))
                model = SettingsService.Default?.GetCodexModel();
            else if (isClaude && !claudeModel)
                model = null;

            string effort = isCodex ? NormalizeEffort(preferredReasoningEffort) ?? NormalizeEffort(SettingsService.Default?.GetCodexEffort()) : null;
            var selected = isCodex ? GetCodexModels().FirstOrDefault(choice => choice.Id == model) : null;
            if (selected != null && selected.ReasoningEfforts.Length > 0 && effort != null && !selected.ReasoningEfforts.Contains(effort))
                throw new InvalidOperationException($"Model {model} does not support reasoning effort {effort}. Choose a supported profile effort.");
            string encodedInstructions = Convert.ToBase64String(Encoding.UTF8.GetBytes(instructions ?? ""));
            return $"$env:MULTITERMINAL_AI_MODEL = '{Escape(model)}'; $env:MULTITERMINAL_AI_EFFORT = '{Escape(effort)}'; $env:MULTITERMINAL_AI_PROFILE_INSTRUCTIONS_B64 = '{encodedInstructions}'; {command}";
        }

        public static string NormalizeEffort(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            value = value.Trim().ToLowerInvariant();
            if (!new[] { "low", "medium", "high", "xhigh", "max", "ultra" }.Contains(value))
                throw new ArgumentException("Unsupported reasoning effort: " + value);
            return value;
        }

        public static bool IsClaudeModel(string model)
        {
            return !string.IsNullOrWhiteSpace(model) &&
                (model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(model, "sonnet", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(model, "opus", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(model, "haiku", StringComparison.OrdinalIgnoreCase));
        }

        private static string Escape(string value) => (value ?? "").Replace("'", "''");
    }
}
