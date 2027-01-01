using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace MultiTerminal.Services
{
    internal sealed record ProjectFolderAccess(string Path, bool Writable, string Rules)
    {
        public const string CodexProfile = "multiterminal_project_folders";

        internal static ProjectFolderAccess[] Normalize(IEnumerable<ProjectFolderAccess> folders)
        {
            var result = folders.Select(folder =>
            {
                if (string.IsNullOrWhiteSpace(folder.Path) || !PathIsLiteralAbsoluteFolder(folder.Path.Trim()))
                    throw new ArgumentException("Choose an absolute folder path.");
                string path = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder.Path.Trim()));
                return folder with { Path = path, Rules = folder.Rules?.Trim() ?? "" };
            }).ToArray();

            if (result.Select(folder => folder.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Length)
                throw new ArgumentException("Enter each folder only once.");
            return result;
        }

        private static bool PathIsLiteralAbsoluteFolder(string path)
        {
            if (!System.IO.Path.IsPathFullyQualified(path) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
                return false;
            int firstNonRootCharacter = System.IO.Path.GetPathRoot(path).Length;
            return path.IndexOfAny(['*', '?', '[', ']']) < 0 && path.IndexOf(':', firstNonRootCharacter) < 0;
        }

        internal static string Instructions(IReadOnlyList<ProjectFolderAccess> folders)
        {
            if (folders.Count == 0) return "";
            var entries = folders.Select(folder => new
            {
                path = folder.Path,
                access = folder.Writable ? "read/write" : "read-only",
                rules = folder.Rules
            });
            return "\n\nProject folder access rules: " + JsonSerializer.Serialize(entries) + "\n"
                + "The most specific folder entry applies. Keep read-only folders unchanged and do not use other tools or permission escalation to write there. "
                + "Read/write allows edits within the current task authorization and the folder's rules. "
                + "Keep unlisted folders read-only. Follow the owning project's instructions and any stricter source or production restrictions. "
                + "Folder rules do not grant authority to publish, deploy, send data, or change original evidence.";
        }

        internal static object CodexPermissions(IReadOnlyList<ProjectFolderAccess> folders)
        {
            // Absolute rules keep the working directory read-only unless it is explicitly covered by a write grant.
            var filesystem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [":root"] = "read" };
            foreach (var folder in folders)
                filesystem.Add(folder.Path, folder.Writable ? "write" : "read");
            return new Dictionary<string, object>
            {
                [CodexProfile] = new { filesystem, network = new { enabled = false } }
            };
        }
    }
}
