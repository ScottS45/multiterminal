using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed class ConversationAttachment
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; }
        public string Path { get; set; }
        public string Mime { get; set; }
    }

    public sealed class ConversationMessage
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Role { get; set; }
        public string Text { get; set; } = "";
        public List<ConversationAttachment> Attachments { get; set; } = new();
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class HelperTaskBinding
    {
        public string NativeThreadId { get; set; }
        public string RootThreadId { get; set; }
        public string ProjectId { get; set; }
        public string TaskId { get; set; }
        public string ExpectedAssignee { get; set; }
        public DateTime ExpectedUpdatedAt { get; set; }
    }

    public sealed class CompactionContinuationState
    {
        public string ThreadId { get; set; }
        public string TurnId { get; set; }
        public string ItemId { get; set; }
        public string TaskId { get; set; }
        public DateTime TaskRevision { get; set; }
        public string State { get; set; }
        public string NextAction { get; set; }
    }

    public sealed class ConversationSession
    {
        private const string RegistrationPrefix = "Conversation-";

        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string ProjectId { get; set; }
        public string ProjectName { get; set; }
        public string WorkingDirectory { get; set; }
        public string ProfileId { get; set; }
        public string Provider { get; set; } = "codex";
        public string Model { get; set; }
        public string Effort { get; set; }
        public string ThreadId { get; set; }
        public string RegisteredIdentity { get; set; }
        public string TaskId { get; set; }
        public bool AutoCheckpoint { get; set; } = true;
        public AssignmentBudget Budget { get; set; }
        public string Title { get; set; } = "New conversation";
        public bool HasCustomTitle { get; set; }
        public int? TabColorArgb { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        public List<ConversationMessage> Messages { get; set; } = new();
        public Dictionary<string, JsonElement> Helpers { get; set; } = new();
        public List<JsonElement> Activities { get; set; } = new();
        public Dictionary<string, JsonElement> TokenUsage { get; set; } = new();
        public Dictionary<string, string> HelperTaskIds { get; set; } = new();
        public List<HelperTaskBinding> HelperTaskBindings { get; set; } = new();
        public CompactionContinuationState CompactionContinuation { get; set; }

        internal string RegistrationName => RegistrationPrefix + Id;

        internal static bool IsRegistrationName(string name) =>
            name != null && name.StartsWith(RegistrationPrefix, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(name.AsSpan(RegistrationPrefix.Length), "N", out _);
    }

    public sealed class ConversationStore
    {
        private readonly object _gate = new();
        private readonly ConversationHistoryService _history;
        public string Root { get; }
        public string AttachmentRoot { get; }

        public ConversationStore(string root = null, TaskDatabase historyDatabase = null)
        {
            if (historyDatabase != null) _history = new ConversationHistoryService(historyDatabase);
            Root = root ?? System.IO.Path.Combine(CodexEdition.LocalRoot, "Conversations");
            AttachmentRoot = System.IO.Path.Combine(Root, "attachments");
            Directory.CreateDirectory(AttachmentRoot);
        }

        // OS handles are released after process exit. Lock stable native and task identities too.
        private FileStream AcquireKey(string key)
        {
            string name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
            return new FileStream(System.IO.Path.Combine(Root, name + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }

        public FileStream AcquireNativeThreadOwnership(string threadId)
        {
            try { return AcquireKey("native:" + threadId); }
            catch (IOException) { throw new InvalidOperationException("This native thread is already owned by another session."); }
        }

        private static string TaskOwnershipKey(string projectId, string taskId) => "task:" + projectId.ToUpperInvariant() + ":" + taskId.ToUpperInvariant();

        public FileStream AcquireTaskOwnership(string projectId, string taskId)
        {
            try { return AcquireKey(TaskOwnershipKey(projectId, taskId)); }
            catch (IOException) { throw new InvalidOperationException("A conversation still owns this task. Finish or stop its work and close it before handing off."); }
        }

        public List<FileStream> AcquireOwnership(ConversationSession session)
        {
            if (!Guid.TryParseExact(session.Id, "N", out _)) throw new ArgumentException("Invalid conversation ID.");
            var keys = new List<string> { "conversation:" + session.Id };
            if (!string.IsNullOrWhiteSpace(session.ThreadId)) keys.Add("native:" + session.ThreadId);
            if (!string.IsNullOrWhiteSpace(session.TaskId)) keys.Add(TaskOwnershipKey(session.ProjectId, session.TaskId));
            var handles = new List<FileStream>();
            try
            {
                foreach (string key in keys.OrderBy(value => value, StringComparer.Ordinal))
                {
                    handles.Add(AcquireKey(key));
                }
                return handles;
            }
            catch (IOException)
            {
                foreach (var handle in handles) handle.Dispose();
                throw new InvalidOperationException("This conversation, native thread, or task is already owned by another session. Close or hand off that session before continuing.");
            }
        }

        public void Save(ConversationSession session, bool indexHistory = true)
        {
            if (!Guid.TryParseExact(session.Id, "N", out _)) throw new ArgumentException("Invalid conversation ID.");
            string path = System.IO.Path.Combine(Root, session.Id + ".json");
            lock (_gate)
            {
                session.UpdatedUtc = DateTime.UtcNow;
                string temporary = path + ".tmp";
                File.WriteAllText(temporary, JsonSerializer.Serialize(session));
                File.Move(temporary, path, overwrite: true);
            }

            // JSON remains authoritative if the optional searchable-history bridge fails.
            if (indexHistory && _history != null)
            {
                try { _history.IndexSavedConversation(path); }
                catch (Exception error) { System.Diagnostics.Trace.TraceError("Conversation history indexing failed for {0}: {1}", session.Id, error.GetType().Name); }
            }
        }

        public ConversationSession Load(string id, string projectId)
        {
            if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid conversation ID.");
            var session = JsonSerializer.Deserialize<ConversationSession>(File.ReadAllText(System.IO.Path.Combine(Root, id + ".json")));
            if (session?.ProjectId != projectId) throw new InvalidOperationException("Conversation belongs to another project.");
            return session;
        }

        public List<ConversationSession> List(string projectId, int limit = 100)
        {
            var result = new List<ConversationSession>();
            foreach (string path in Directory.EnumerateFiles(Root, "*.json"))
            {
                try
                {
                    var session = JsonSerializer.Deserialize<ConversationSession>(File.ReadAllText(path));
                    if (session?.ProjectId == projectId) result.Add(session);
                }
                catch (Exception error) when (error is IOException || error is JsonException || error is UnauthorizedAccessException)
                {
                    // Preserve unreadable history for recovery; do not replace or delete it.
                }
            }
            return result.OrderByDescending(session => session.UpdatedUtc).Take(limit).ToList();
        }

        public ConversationAttachment AddImage(byte[] bytes, string name)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > 20 * 1024 * 1024)
                throw new InvalidOperationException("Choose an image smaller than 20 MB.");
            string extension;
            string mime;
            if (bytes.Length > 8 && bytes[0] == 137 && bytes[1] == 80 && bytes[2] == 78 && bytes[3] == 71) { extension = ".png"; mime = "image/png"; }
            else if (bytes.Length > 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255) { extension = ".jpg"; mime = "image/jpeg"; }
            else if (bytes.Length > 6 && bytes[0] == 71 && bytes[1] == 73 && bytes[2] == 70) { extension = ".gif"; mime = "image/gif"; }
            else if (bytes.Length > 12 && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") { extension = ".webp"; mime = "image/webp"; }
            else throw new InvalidOperationException("Supported image formats: PNG, JPEG, GIF and WebP.");
            var attachment = new ConversationAttachment { Name = System.IO.Path.GetFileName(name ?? "Pasted image"), Mime = mime };
            attachment.Path = System.IO.Path.Combine(AttachmentRoot, attachment.Id + extension);
            File.WriteAllBytes(attachment.Path, bytes);
            return attachment;
        }

        public bool OwnsAttachment(ConversationAttachment attachment)
        {
            if (attachment?.Path == null) return false;
            string path = System.IO.Path.GetFullPath(attachment.Path);
            return path.StartsWith(System.IO.Path.GetFullPath(AttachmentRoot) + System.IO.Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        }
    }
}
