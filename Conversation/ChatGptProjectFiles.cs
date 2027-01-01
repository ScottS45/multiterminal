using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    internal static class ChatGptProjectFiles
    {
        private const int MaxBytes = 1024 * 1024;
        private static readonly UTF8Encoding Utf8 = new(false, true);

        private static object Schema(string name, string description, params string[] fields) => new
        {
            type = "function", name, description,
            parameters = new { type = "object", properties = fields.ToDictionary(x => x, x => (object)new { type = "string" }), required = fields, additionalProperties = false }
        };

        internal static IReadOnlyList<object> Schemas { get; } = new object[]
        {
            Schema("list_project_files", "List immediate entries in a project directory.", "path"),
            Schema("read_project_file", "Read a text project file up to 1 MB (UTF-8, UTF-16 with BOM, or Windows-1252).", "path"),
            Schema("search_project_files", "Search text files recursively for literal text; results are bounded.", "path", "query"),
            Schema("edit_project_file", "Replace exactly one matching string in a writable text file, retaining a backup.", "path", "old_text", "new_text"),
            Schema("create_project_file", "Create a new UTF-8 file in an existing writable directory.", "path", "content")
        };

        internal static async Task<string> ExecuteAsync(string name, JsonElement arguments, string projectRoot, string workspace,
            IReadOnlyList<ProjectFolderAccess> folders, CancellationToken cancellationToken)
        {
            string Arg(string key) => arguments.ValueKind == JsonValueKind.Object && arguments.TryGetProperty(key, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ArgumentException($"Missing string argument: {key}.");
            string root = AntigravityFilePermissions.DrivePath(projectRoot) ?? throw new ArgumentException("Invalid project root.");
            string local = AntigravityFilePermissions.DrivePath(workspace) ?? root;
            string path = AntigravityFilePermissions.DrivePath(Arg("path"), local) ?? throw new ArgumentException("Invalid path.");
            bool write = name is "edit_project_file" or "create_project_file";
            CheckPath(path, root, local, folders, write, name == "create_project_file");
            switch (name)
            {
                case "list_project_files":
                    return JsonSerializer.Serialize(new { entries = Directory.EnumerateFileSystemEntries(path).Where(p => SafeChild(p, root, local, folders)).Take(500).Select(p => new { name = Path.GetFileName(p), directory = Directory.Exists(p) }).ToArray() });
                case "read_project_file":
                    return JsonSerializer.Serialize(new { path, content = await ReadText(path, cancellationToken) });
                case "search_project_files":
                    string query = Arg("query");
                    if (string.IsNullOrEmpty(query) || query.Length > 500) throw new ArgumentException("Search text must contain 1 to 500 characters.");
                    var results = new List<object>();
                    var pending = new Stack<string>();
                    pending.Push(path);
                    int visited = 0;
                    while (pending.Count > 0 && visited < 5000 && results.Count < 100)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        foreach (string child in Directory.EnumerateFileSystemEntries(pending.Pop()))
                        {
                            if (++visited > 5000 || results.Count >= 100) break;
                            if (!SafeChild(child, root, local, folders)) continue;
                            if (Directory.Exists(child)) { pending.Push(child); continue; }
                            try
                            {
                                string content = await ReadText(child, cancellationToken);
                                string[] lines = content.Split('\n');
                                for (int i = 0; i < lines.Length && results.Count < 100; i++)
                                    if (lines[i].Contains(query, StringComparison.OrdinalIgnoreCase))
                                        results.Add(new { path = child, line = i + 1, text = lines[i].TrimEnd('\r')[..Math.Min(lines[i].TrimEnd('\r').Length, 1000)] });
                            }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { }
                        }
                    }
                    return JsonSerializer.Serialize(new { results, truncated = visited >= 5000 || results.Count >= 100 });
                case "edit_project_file":
                    var originalFile = await ReadData(path, cancellationToken);
                    string original = originalFile.text;
                    string oldText = Arg("old_text"), newText = Arg("new_text");
                    int index = oldText.Length == 0 ? -1 : original.IndexOf(oldText, StringComparison.Ordinal);
                    if (index < 0 || original.IndexOf(oldText, index + 1, StringComparison.Ordinal) >= 0)
                        throw new InvalidOperationException("The old text must match exactly once.");
                    return await Write(path, original[..index] + newText + original[(index + oldText.Length)..], root, local, folders, false, cancellationToken, originalFile.encoding, originalFile.preamble, original);
                case "create_project_file":
                    return await Write(path, Arg("content"), root, local, folders, true, cancellationToken);
                default: throw new ArgumentException("Unknown project file tool.");
            }
        }

        private static void CheckPath(string path, string root, string local, IReadOnlyList<ProjectFolderAccess> folders, bool write, bool allowMissing)
        {
            if (AntigravityFilePermissions.IsPrivate(path)) throw new UnauthorizedAccessException("Private paths are unavailable.");
            var match = (folders ?? Array.Empty<ProjectFolderAccess>()).Select(f => (folder: f, path: AntigravityFilePermissions.DrivePath(f.Path)))
                .Where(f => AntigravityFilePermissions.Contains(f.path, path)).OrderByDescending(f => f.path.Length).FirstOrDefault();
            if (write ? match.folder == null || !match.folder.Writable : match.folder == null && !AntigravityFilePermissions.Contains(root, path) && !AntigravityFilePermissions.Contains(local, path))
                throw new UnauthorizedAccessException("Path is outside the permitted project folders.");
            bool first = true;
            for (string item = path; item != null; item = Path.GetDirectoryName(item))
            {
                try
                {
                    var attributes = File.GetAttributes(item);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new UnauthorizedAccessException("Links and reparse points are unavailable.");
                }
                catch (FileNotFoundException) when (first && allowMissing) { }
                first = false;
            }
        }

        private static bool SafeChild(string path, string root, string local, IReadOnlyList<ProjectFolderAccess> folders)
        {
            try { CheckPath(path, root, local, folders, false, false); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }

        private static async Task<string> ReadText(string path, CancellationToken token) => (await ReadData(path, token)).text;

        private static async Task<(string text, Encoding encoding, byte[] preamble)> ReadData(string path, CancellationToken token)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (stream.Length > MaxBytes) throw new IOException("File exceeds the 1 MB limit.");
            byte[] data = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(data, token);
            Encoding encoding = Utf8;
            int offset = 0;
            if (data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) offset = 3;
            else if (data.AsSpan().StartsWith(new byte[] { 0xFF, 0xFE })) { encoding = new UnicodeEncoding(false, false, true); offset = 2; }
            else if (data.AsSpan().StartsWith(new byte[] { 0xFE, 0xFF })) { encoding = new UnicodeEncoding(true, false, true); offset = 2; }
            string result;
            try { result = encoding.GetString(data, offset, data.Length - offset); }
            catch (DecoderFallbackException) when (offset == 0)
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                encoding = Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
                result = encoding.GetString(data);
            }
            if (result.Contains('\0')) throw new IOException("Binary files are unavailable.");
            return (result, encoding, data[..offset]);
        }

        private static async Task<string> Write(string path, string content, string root, string local, IReadOnlyList<ProjectFolderAccess> folders, bool create, CancellationToken token, Encoding encoding = null, byte[] preamble = null, string expected = null)
        {
            byte[] encoded = (encoding ?? Utf8).GetBytes(content);
            byte[] bytes = (preamble ?? Array.Empty<byte>()).Concat(encoded).ToArray();
            if (bytes.Length > MaxBytes) throw new IOException("File exceeds the 1 MB limit.");
            string temp = Path.Combine(Path.GetDirectoryName(path), ".multiterminal-" + Guid.NewGuid().ToString("N") + ".tmp");
            string backupDirectory = Path.Combine(MultiTerminal.Services.CodexEdition.StateRoot, "backups", "chatgpt-files");
            string backup = create ? null : Path.Combine(backupDirectory, Guid.NewGuid().ToString("N") + "-" + Path.GetFileName(path));
            CheckPath(temp, root, local, folders, true, true);
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                    await output.WriteAsync(bytes, token);
                CheckPath(path, root, local, folders, true, create);
                if (create) File.Move(temp, path, false);
                else
                {
                    if (await ReadText(path, token) != expected) throw new IOException("File changed during editing; retry with current contents.");
                    Directory.CreateDirectory(backupDirectory);
                    File.Copy(path, backup, false);
                    if (await ReadText(path, token) != expected) throw new IOException("File changed during editing; backup retained and edit cancelled.");
                    File.Move(temp, path, true);
                }
                return JsonSerializer.Serialize(new { path, backup, created = create });
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
