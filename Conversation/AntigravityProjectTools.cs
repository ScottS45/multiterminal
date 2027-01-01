using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MultiTerminal.Conversation
{
    internal static class AntigravityProjectTools
    {
        private static string Root => MultiTerminal.Services.CodexEdition.CompanionToolsRoot;
        internal const string Name = "project-local-tools";

        internal static bool HasClarionProjectBinding(string workspace)
        {
            if (string.IsNullOrWhiteSpace(workspace) || !Path.IsPathFullyQualified(workspace)) return false;
            try
            {
                using var registry = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "integrations", "task-checkpoints", "registry.json")));
                var roots = registry.RootElement.GetProperty("roots").EnumerateObject().ToArray();
                string Scope(string path)
                {
                    string canonical = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
                    return roots.Where(item => canonical.Equals(item.Name, StringComparison.OrdinalIgnoreCase)
                            || canonical.StartsWith(item.Name + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        .OrderByDescending(item => item.Name.Length).Select(item => item.Value.GetString()).FirstOrDefault();
                }
                string scope = Scope(workspace);
                if (string.IsNullOrEmpty(scope) || scope == "shared") return false;
                using var profiles = JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, "services", "clarion-http", "projects.json")));
                return profiles.RootElement.GetProperty("projects").EnumerateArray().Any(item =>
                    Scope(Path.GetDirectoryName(item.GetProperty("solution_path").GetString())) == scope);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                    or ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                return false;
            }
        }

        internal static object Build(IEnumerable<string> enabled, string projectRoot, string workingDirectory)
        {
            // Offer only project-enabled local capabilities; the bridge checks each operation and scope.
            var supported = new[] { "ai-tools", "clarion-assistant" };
            var selected = supported.Intersect(enabled ?? [], StringComparer.OrdinalIgnoreCase).ToArray();
            if (selected.Length == 0 || string.IsNullOrWhiteSpace(projectRoot) || string.IsNullOrWhiteSpace(workingDirectory))
                return null;
            string python = Path.Combine(Root, "environments", "analysis", "Scripts", "python.exe");
            string bridge = Path.Combine(Root, "integrations", "antigravity_project_tools.py");
            if (!File.Exists(python) || !File.Exists(bridge)) return null;
            return new
            {
                name = Name,
                command = python,
                args = new[] { "-E", "-s", "-B", bridge },
                env = new[]
                {
                    new { name = "MULTITERMINAL_AUTHORIZED_TOOLS", value = string.Join(",", selected) },
                    new { name = "MULTITERMINAL_PROJECT_ROOT", value = projectRoot },
                    new { name = "MULTITERMINAL_TOOL_WORKSPACE", value = workingDirectory }
                }
            };
        }
    }
}
