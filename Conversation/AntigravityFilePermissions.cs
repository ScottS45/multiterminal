using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MultiTerminal.Services;
using static MultiTerminal.Conversation.AntigravityConversationClient;

namespace MultiTerminal.Conversation
{
    internal static class AntigravityFilePermissions
    {
        private static readonly HashSet<string> ContentExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            "html", "htm", "css", "js", "mjs", "ts", "tsx", "jsx", "cs", "clw", "inc", "py", "md", "txt", "xml", "sql", "java"
        };
        private static readonly HashSet<string> PrivateSegments = new(StringComparer.OrdinalIgnoreCase)
        {
            ".git", ".codex", ".agents", ".ssh", ".aws", ".gemini", ".gnupg", ".netrc", ".npmrc", ".pypirc", "token.txt", "clarion-assistant-http.toml", "codex-config.http.candidate.toml"
        };

        internal static string ApprovalOption(JsonElement request, string workspace, string projectRoot,
            IReadOnlyList<ProjectFolderAccess> folders, out string tool, string userProfile = null,
            string sharedToolsRoot = null)
        {
            sharedToolsRoot ??= MultiTerminal.Services.CodexEdition.CompanionToolsRoot;
            var call = Property(request, "toolCall");
            string name = Text(call, "name"), kind = Text(call, "kind");
            var input = Property(call, "rawInput");
            tool = null;
            if (input.ValueKind != JsonValueKind.Object) return null;

            bool nativeRead = name == "read_file" && kind == "read";
            bool nativeEdit = name == "edit_file" && kind == "edit";
            bool nativeWrite = name == "write_file" && kind == "edit";
            string search = name switch
            {
                "mcp_multiterminal_search_files" => "search_files",
                "mcp_multiterminal_search_code" => "search_code",
                "call_mcp_tool" when Text(input, "ServerName") == "multiterminal" => Text(input, "ToolName"),
                _ => null
            };
            if (!nativeRead && !nativeEdit && !nativeWrite && search is not ("search_files" or "search_code")) return null;
            if (name == "call_mcp_tool") input = Property(input, "Arguments");
            if (input.ValueKind != JsonValueKind.Object) return null;

            // Only the observed single-file ACP operations have automatic access. An arbitrary command never inherits it.
            if (nativeRead && input.EnumerateObject().Any(item => item.Name is not ("Path" or "StartLine" or "EndLine"))
                || nativeEdit && input.EnumerateObject().Any(item => item.Name is not ("Path" or "Target" or "Replacement"))
                || nativeWrite && (input.EnumerateObject().Any(item => item.Name is not ("Path" or "Content" or "Overwrite"))
                    || Property(input, "Content").ValueKind != JsonValueKind.String
                    || Property(input, "Overwrite").ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
                return null;
            if (search != null && !SafeSearch(input, search)) return null;
            string rawPath = Text(input, nativeRead || nativeEdit || nativeWrite ? "Path" : "path");
            if (nativeWrite && rawPath != null && rawPath.Replace('/', '\\').Split('\\').Contains("..")) return null;
            // Ripgrep runs in the broker's working directory. Only its unchanged absolute path can inherit this grant.
            if (search != null && (rawPath is not [_, ':', '\\' or '/', ..] || Path.EndsInDirectorySeparator(rawPath)))
                return null;
            string path = DrivePath(rawPath, workspace);
            if (path == null) return null;
            string local = DrivePath(workspace), project = DrivePath(projectRoot);
            if (local == null || project == null) return null;
            string profile = userProfile ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            bool globalInstructions = nativeRead && IsGlobalInstructions(path, profile);
            bool skillReference = nativeRead && IsSkillReference(path, profile, project, sharedToolsRoot);
            if (IsPrivate(path) && !globalInstructions && !skillReference) return null;
            var matchingFolder = folders.Where(folder => Contains(DrivePath(folder.Path), path))
                .MaxBy(folder => DrivePath(folder.Path).Length);
            bool inScope = matchingFolder != null || Contains(local, path) || Contains(project, path);
            // An explicit folder rule overrides the default write access within the project root.
            bool writable = matchingFolder?.Writable ?? Contains(project, path);
            if ((nativeEdit || nativeWrite ? writable : nativeRead || inScope)
                && (nativeWrite ? HasSafeWritePath(path) : HasOrdinaryPath(path, directory: search != null)))
            {
                tool = search ?? name;
                return AntigravityHelperPermissions.OneTimeOption(request, "allow_once");
            }
            return null;
        }

        private static bool IsGlobalInstructions(string path, string userProfile)
        {
            // The shared guidance is readable without exposing the rest of the Codex installation or user settings.
            string profile = DrivePath(userProfile);
            return profile != null && path.Equals(Path.Combine(profile, ".codex", "AGENTS.md"), StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSkillReference(string path, string profile, string project, string sharedToolsRoot)
        {
            // Only the designated skills directories bypass their enclosing private settings directory.
            foreach (var (owner, directory) in new[]
            {
                (DrivePath(profile), ".codex"), (DrivePath(profile), ".agents"),
                (project, ".agents"), (DrivePath(sharedToolsRoot), ".agents")
            })
            {
                if (owner == null || IsPrivate(owner)) continue;
                string root = Path.Combine(owner, directory, "skills");
                if (!Contains(root, path) || path.Length <= root.Length) continue;
                if (!path[(root.Length + 1)..].Split('\\').Any(IsPrivateSegment)) return true;
            }
            return false;
        }

        internal static bool Contains(string root, string path) => root != null &&
            (path.Equals(root, StringComparison.OrdinalIgnoreCase)
                || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + "\\", StringComparison.OrdinalIgnoreCase));

        internal static string DrivePath(string value, string relativeTo = null)
        {
            if (string.IsNullOrWhiteSpace(value) || value != value.Trim()
                || value.Any(character => char.IsControl(character) || character is '"' or '<' or '>' or '|' or '*' or '?'))
                return null;
            // ACP uses both drive paths and /C:/… on Windows. Reject device, network and alternate stream paths.
            string path = value.Replace('/', '\\');
            if (path is ['\\', _, ':', '\\', ..]) path = path[1..];
            if (path.StartsWith('\\') || Path.IsPathRooted(path) && !Path.IsPathFullyQualified(path)) return null;
            try
            {
                if (!Path.IsPathFullyQualified(path) && relativeTo == null) return null;
                string full = Path.TrimEndingDirectorySeparator(Path.IsPathFullyQualified(path)
                    ? Path.GetFullPath(path) : Path.GetFullPath(path, relativeTo));
                if (full.Length < 3 || !char.IsAsciiLetter(full[0]) || full[1] != ':' || full[2] != '\\'
                    || full.IndexOf(':', 2) >= 0) return null;
                return full[3..].Split('\\').Any(segment => segment.EndsWith('.') || segment.EndsWith(' ')) ? null : full;
            }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
        }

        internal static bool IsPrivate(string path) => path[3..].Split('\\').Any(IsPrivateSegment);

        internal static bool IsPrivateSegment(string segment) =>
            PrivateSegments.Contains(segment) || segment.Equals(".env", StringComparison.OrdinalIgnoreCase)
            || segment.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
            || segment.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase)
            || segment.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase)
            || Path.GetExtension(segment).ToLowerInvariant() is ".pem" or ".key" or ".pfx" or ".p12";

        private static bool HasOrdinaryPath(string path, bool directory)
        {
            // An apparent child can escape the grant through a junction or symbolic link at any level.
            try
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.Directory) != directory) return false;
                for (string item = path; item != null; item = Path.GetDirectoryName(item))
                {
                    if (File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint)) return false;
                }
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        private static bool HasSafeWritePath(string path)
        {
            // New files may have missing parents, but every existing component must be an ordinary path.
            try
            {
                bool target = true;
                for (string item = path; item != null; item = Path.GetDirectoryName(item))
                {
                    try
                    {
                        var attributes = File.GetAttributes(item);
                        if (attributes.HasFlag(FileAttributes.ReparsePoint)
                            || attributes.HasFlag(FileAttributes.Directory) == target) return false;
                    }
                    catch (FileNotFoundException) { }
                    catch (DirectoryNotFoundException) { }
                    target = false;
                }
                return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        private static bool SafeSearch(JsonElement input, string search)
        {
            // The existing search tools run ripgrep directly. Its config can change traversal and preprocessors.
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("RIPGREP_CONFIG_PATH"))) return false;
            string type = Text(input, "fileType"), glob = Text(input, "glob");
            if (type != null && (type.Length > 24 || type.Any(character => !char.IsAsciiLetterOrDigit(character))))
                return false;
            if (glob != null && (!glob.StartsWith("*.", StringComparison.Ordinal) || !ContentExtensions.Contains(glob[2..])))
                return false;
            if (search == "search_files") return true;
            string pattern = Text(input, "pattern");
            return glob != null && !string.IsNullOrWhiteSpace(pattern) && pattern.Length <= 240
                && !pattern.Any(character => char.IsControl(character) || character is '"' or '\\');
        }
    }
}
