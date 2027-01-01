using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace MultiTerminal.FilePreviewPanel
{
    internal static class ArtifactPath
    {
        private static readonly HashSet<string> PreviewExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".html", ".htm", ".md", ".txt", ".log", ".csv", ".tsv", ".pdf",
            ".cs", ".ps1", ".py", ".js", ".ts", ".tsx", ".jsx", ".sql", ".css", ".json", ".xml",
            ".clw", ".inc", ".tpl", ".yaml", ".yml", ".ini", ".toml", ".rs", ".c", ".h", ".cpp"
        };

        internal static string ImageMime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".bmp" => "image/bmp",
            ".ico" => "image/x-icon",
            _ => null
        };

        private static bool IsPreviewFile(string path) =>
            PreviewExtensions.Contains(Path.GetExtension(path)) || ImageMime(path) != null;

        internal static bool CanRenderPreview(string path) => !string.IsNullOrWhiteSpace(path) &&
            !string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase) && IsPreviewFile(path);

        // A clicked HTML section link has a filesystem target and a separate browser fragment.
        internal static (string Reference, string Fragment) SplitHtmlSection(string reference)
        {
            int separator = reference.IndexOf('#', StringComparison.Ordinal);
            if (separator <= 0 || separator == reference.Length - 1) return (reference, null);
            string file = reference[..separator];
            return Path.GetExtension(file).ToLowerInvariant() is ".html" or ".htm"
                ? (file, reference[(separator + 1)..]) : (reference, null);
        }

        internal static string BuildHtmlSectionUri(string path, string fragment) =>
            new UriBuilder(new Uri(path)) { Fragment = Uri.EscapeDataString(Uri.UnescapeDataString(fragment)) }.Uri.AbsoluteUri;

        // An optional image folder is read from desktop state and keyed to the owning project.
        internal static string ReadProjectImageRoot(string settingsPath, string projectId)
        {
            try
            {
                if (!File.Exists(settingsPath)) return null;
                using var settings = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (settings.RootElement.ValueKind != JsonValueKind.Object ||
                    !settings.RootElement.TryGetProperty(projectId, out var entry) ||
                    entry.ValueKind != JsonValueKind.String) return null;
                string folder = entry.GetString();
                if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return null;
                string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
                string drive = Path.GetPathRoot(root);
                return drive.Length == 3 && drive[1] == ':' && !Path.EndsInDirectorySeparator(root) &&
                    new DriveInfo(drive).DriveType != DriveType.Network && Directory.Exists(root) ? root : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException or NotSupportedException)
            {
                return null;
            }
        }

        internal static (string Path, string Root) ResolveConversationReference(string workspace, string imageRoot, string reference)
        {
            string path = Resolve(workspace, reference);
            if (path != null) return (path, workspace);
            if (imageRoot != null) path = Resolve(imageRoot, reference, absoluteImageOnly: true);
            return path != null ? (path, imageRoot) : (null, null);
        }

        private static List<string> ReadProjectApprovedPaths(string settingsPath, string projectId)
        {
            var files = new List<string>();
            try
            {
                if (!File.Exists(settingsPath)) return files;
                using var settings = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (settings.RootElement.ValueKind != JsonValueKind.Object ||
                    !settings.RootElement.TryGetProperty(projectId, out var entries) ||
                    entries.ValueKind != JsonValueKind.Array) return files;
                foreach (var entry in entries.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.String) continue;
                    string path = entry.GetString();
                    if (Path.IsPathFullyQualified(path)) files.Add(path);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or JsonException or NotSupportedException) { }
            return files;
        }

        // Shared source and evidence files are approved individually in desktop state, never by directory.
        internal static List<string> ReadProjectSourceFiles(string settingsPath, string projectId)
        {
            var files = new List<string>();
            foreach (string path in ReadProjectApprovedPaths(settingsPath, projectId))
            {
                if (Path.GetExtension(path).ToLowerInvariant() is not (".clw" or ".inc" or ".tpl" or ".txt" or ".json")) continue;
                string approved = Resolve(Path.GetDirectoryName(path), path, absoluteOnly: true);
                if (approved != null) files.Add(approved);
            }
            return files;
        }

        // A folder grant is for opening that folder in Explorer. It grants no file-preview access.
        internal static string ResolveConversationFolder(string workspace, string settingsPath, string projectId, string reference)
        {
            string folder = Resolve(workspace, reference, directory: true);
            if (folder != null) return folder;
            foreach (string approved in ReadProjectApprovedPaths(settingsPath, projectId))
            {
                string path = Path.TrimEndingDirectorySeparator(approved);
                string parent = Path.GetDirectoryName(path);
                folder = Resolve(parent, reference, absoluteOnly: true, directory: true);
                if (folder != null && string.Equals(Resolve(parent, path, absoluteOnly: true, directory: true),
                    folder, StringComparison.OrdinalIgnoreCase)) return folder;
            }
            return null;
        }

        internal static (string Path, string Root) ResolveApprovedSourceReference(IEnumerable<string> approvedFiles, string reference)
        {
            foreach (string approved in approvedFiles)
            {
                string root = Path.GetDirectoryName(approved);
                if (string.Equals(Resolve(root, reference, absoluteOnly: true), approved, StringComparison.OrdinalIgnoreCase))
                    return (approved, root);
            }
            return (null, null);
        }

        // Additional image folders accept absolute image references only. Relative links keep their workspace meaning.
        internal static string Resolve(string root, string reference, bool absoluteImageOnly = false, bool absoluteOnly = false, bool directory = false) =>
            ResolveCore(root, reference, absoluteImageOnly, absoluteOnly, directory, requireContainment: true);

        // Resolve links that the user explicitly clicks. Inline previews use the contained resolver instead.
        internal static (string Path, bool IsDirectory) ResolveLocalLinkCandidate(string workspace, string reference)
        {
            string file = ResolveCore(workspace, reference, false, false, false, requireContainment: false);
            if (file != null) return (file, false);
            string folder = ResolveCore(workspace, reference, false, false, true, requireContainment: false);
            return (folder, folder != null);
        }

        // Explorer can select other local file types without granting access to preview or launch them.
        internal static string ResolveExplorerFile(string root, string reference, bool requireContainment = true) =>
            ResolveCore(root, reference, false, false, false, requireContainment, requirePreviewType: false);

        internal static bool ShowInExplorer(string root, string path, bool requireContainment = true)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                !Uri.TryCreate(path, UriKind.Absolute, out var fileUri) || !fileUri.IsFile) return false;
            // Revalidate the resolved path without interpreting literal percent escapes as another filename.
            path = ResolveExplorerFile(root, fileUri.AbsoluteUri, requireContainment);
            if (path == null) return false;
            string explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            // Explorer expects /select and the quoted file path in one comma-delimited argument.
            using var process = Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false });
            return true;
        }

        private static string ResolveCore(string root, string reference, bool absoluteImageOnly, bool absoluteOnly,
            bool directory, bool requireContainment, bool requirePreviewType = true)
        {
            if (string.IsNullOrWhiteSpace(reference) || reference.Length > 32767) return null;
            reference = reference.Trim();
            if (reference.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(reference, UriKind.Absolute, out var uri) || !uri.IsFile || uri.IsUnc) return null;
                reference = uri.LocalPath;
            }
            else
            {
                try { reference = Uri.UnescapeDataString(reference); }
                catch (UriFormatException) { return null; }
            }

            try
            {
                if (reference.Length >= 3 && reference[0] == '/' && reference[2] == ':') reference = reference[1..];
                if (!directory) reference = Regex.Replace(reference, @"(?<=\.[a-zA-Z0-9]{1,12}):\d+(?::\d+)?$", string.Empty);
                if (reference.Length == 0 || reference.StartsWith(@"\\", StringComparison.Ordinal) ||
                    reference.StartsWith("//", StringComparison.Ordinal) ||
                    (Path.IsPathRooted(reference) && !Path.IsPathFullyQualified(reference))) return null;
                if ((absoluteOnly || absoluteImageOnly) && !Path.IsPathFullyQualified(reference)) return null;
                if (absoluteImageOnly && ImageMime(reference) is null or "image/svg+xml") return null;
                string authorizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
                string path = Path.GetFullPath(reference, authorizedRoot);
                if (directory) path = Path.TrimEndingDirectorySeparator(path);

                string drive = Path.GetPathRoot(path);
                if (drive?.Length != 3 || drive[1] != ':' || new DriveInfo(drive).DriveType == DriveType.Network ||
                    (requireContainment && !Within(authorizedRoot, path)) || path.IndexOf(':', 2) >= 0 ||
                    (!directory && requirePreviewType && !IsPreviewFile(path))) return null;
                for (string segment = path; segment != null; segment = Path.GetDirectoryName(segment))
                    if ((File.GetAttributes(segment) & FileAttributes.ReparsePoint) != 0) return null;
                return (directory ? Directory.Exists(path) : File.Exists(path)) ? path : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
        }

        private static bool Within(string root, string path) =>
            path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(path, root, StringComparison.OrdinalIgnoreCase);

        // Check the opened handle as well as the path to prevent a directory swap between validation and read.
        internal static FileStream OpenRead(string root, string reference)
        {
            string path = Resolve(root, reference) ?? throw new IOException("This file is outside the project or unavailable.");
            var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            try
            {
                var finalPath = new StringBuilder(32768);
                uint written = GetFinalPathNameByHandle(stream.SafeFileHandle, finalPath, (uint)finalPath.Capacity, 0);
                if (written == 0 || written >= finalPath.Capacity ||
                    !string.Equals(finalPath.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("The file resolved to a different location.");
                return stream;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle file, StringBuilder path, uint length, uint flags);
    }
}

