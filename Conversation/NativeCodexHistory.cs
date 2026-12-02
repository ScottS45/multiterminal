using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Models;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    internal sealed record DesktopChat(string Id, string Title, string WorkingDirectory, DateTime UpdatedUtc,
        string Model, string Effort, bool Archived)
    {
        public override string ToString() => Title + (Archived ? " (archived)" : "");
    }

    internal sealed class NativeCodexHistory : IDisposable
    {
        private readonly CodexConversationClient _client = new();
        private readonly Project _project;
        private readonly List<(string ProjectId, string Root)> _roots;

        internal NativeCodexHistory(Project project, IEnumerable<Project> projects)
        {
            _project = project;
            _roots = projects.Append(project).SelectMany(item => new[]
                { (item.Id, Root: DirectoryName(item.Path)), (item.Id, Root: DirectoryName(item.SourcePath)) })
                .Where(item => item.Root != null).Distinct().ToList();
        }

        private static string DirectoryName(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal))
                return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
        }

        // A nested registered project owns its own chats. Equal roots shared by two project IDs are ambiguous.
        internal bool BelongsToProject(string cwd)
        {
            string path = DirectoryName(cwd);
            if (path == null) return false;
            var matching = _roots.Where(item => path.Equals(item.Root, StringComparison.OrdinalIgnoreCase) ||
                path.StartsWith(Path.EndsInDirectorySeparator(item.Root) ? item.Root : item.Root + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length == 0) return false;
            int length = matching.Max(item => item.Root.Length);
            return matching.Where(item => item.Root.Length == length)
                .All(item => string.Equals(item.ProjectId, _project.Id, StringComparison.OrdinalIgnoreCase));
        }

        internal Task StartAsync(CancellationToken cancellationToken) =>
            _client.StartHistoryAsync(SettingsService.Default.GetCodexBinaryPath()).WaitAsync(cancellationToken);

        internal async Task<List<DesktopChat>> ListAsync(bool archived, CancellationToken cancellationToken)
        {
            var chats = new List<DesktopChat>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            do
            {
                // App Server's cwd filter is exact. Filter metadata locally to include the project's subdirectories.
                var page = await _client.RequestAsync("thread/list", new
                {
                    currentAccountOnly = true, useStateDbOnly = true, sourceKinds = new[] { "vscode", "cli", "exec", "appServer" },
                    archived, sortKey = "updated_at", limit = 100, cursor
                }).WaitAsync(cancellationToken);
                foreach (var thread in page.GetProperty("data").EnumerateArray())
                {
                    var chat = ParseChat(thread, archived);
                    if (chat != null && seen.Add(chat.Id)) chats.Add(chat);
                }
                cursor = ReadString(page, "nextCursor");
            } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));
            return chats;
        }

        internal DesktopChat ParseChat(JsonElement thread, bool archived)
        {
            string originator = ReadString(thread, "originator");
            string id = ReadString(thread, "id");
            string cwd = ReadString(thread, "cwd");
            if ((!string.Equals(originator, "Codex Desktop", StringComparison.OrdinalIgnoreCase) &&
                 !string.Equals(originator, "codex_work_desktop", StringComparison.OrdinalIgnoreCase)) ||
                !string.IsNullOrEmpty(ReadString(thread, "parentThreadId")) ||
                ReadString(thread, "threadSource") is "subagent" or "guardian_review" ||
                !Guid.TryParseExact(id, "D", out _) || !BelongsToProject(cwd)) return null;

            string title = ReadString(thread, "name");
            if (string.IsNullOrWhiteSpace(title)) title = ReadString(thread, "preview");
            if (string.IsNullOrWhiteSpace(title)) title = "Untitled conversation";
            title = title.Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (title.Length > 120) title = title[..117] + "...";
            return new DesktopChat(id, title, cwd, ReadTimestamp(thread, "updatedAt") ?? DateTime.MinValue,
                ReadString(thread, "model"), ReadString(thread, "reasoningEffort"), archived);
        }

        internal async Task<(List<ConversationMessage> Messages, string NextCursor)> ReadPageAsync(DesktopChat chat,
            string cursor, CancellationToken cancellationToken)
        {
            if (!BelongsToProject(chat.WorkingDirectory)) throw new InvalidOperationException("This chat is outside the selected project.");
            var page = await _client.RequestAsync("thread/turns/list", new
            {
                threadId = chat.Id, itemsView = "full", sortDirection = "desc", limit = 20, cursor
            }).WaitAsync(cancellationToken);
            return (ReadMessages(page, chat.UpdatedUtc), ReadString(page, "nextCursor"));
        }

        internal async Task<DesktopChat> VerifyAsync(DesktopChat chat, CancellationToken cancellationToken)
        {
            var result = await _client.RequestAsync("thread/read", new { threadId = chat.Id, includeTurns = false })
                .WaitAsync(cancellationToken);
            var verified = ParseChat(result.GetProperty("thread"), chat.Archived);
            if (verified == null || !string.Equals(verified.Id, chat.Id, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The original Codex Desktop chat could not be verified in this project.");
            return verified;
        }

        // The result page is newest turn first, while items within each turn are already in reading order.
        internal static List<ConversationMessage> ReadMessages(JsonElement page, DateTime fallback)
        {
            var messages = new List<ConversationMessage>();
            foreach (var turn in page.GetProperty("data").EnumerateArray().Reverse())
            {
                string turnId = ReadString(turn, "id");
                if (!turn.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array) continue;
                foreach (var item in items.EnumerateArray())
                {
                    string kind = ReadString(item, "type");
                    string id = ReadString(item, "id");
                    if (string.IsNullOrWhiteSpace(id) || kind is not ("userMessage" or "agentMessage")) continue;
                    string text = kind == "agentMessage" ? ReadString(item, "text") :
                        item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array
                            ? string.Join("\n", content.EnumerateArray().Select(part => ReadString(part, "type") switch
                            {
                                "text" => ReadString(part, "text"),
                                "image" or "localImage" => "[Image in the original Codex chat]",
                                "file" or "localFile" => "[File in the original Codex chat]",
                                _ => null
                            }).Where(part => !string.IsNullOrWhiteSpace(part))) : null;
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    messages.Add(new ConversationMessage { Id = $"{turnId}:{id}", Role = kind == "userMessage" ? "user" : "assistant",
                        Text = text, CreatedUtc = ReadTimestamp(turn, kind == "userMessage" ? "startedAt" : "completedAt") ?? fallback });
                }
            }
            return messages;
        }

        private static string ReadString(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) &&
            field.ValueKind == JsonValueKind.String ? field.GetString() : null;

        private static DateTime? ReadTimestamp(JsonElement value, string name)
        {
            if (!value.TryGetProperty(name, out var field) || field.ValueKind != JsonValueKind.Number ||
                !field.TryGetInt64(out long seconds) || seconds < 0 || seconds > 253402300799) return null;
            return DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime;
        }

        public void Dispose() => _client.Dispose();
    }
}
