using System;
using System.Collections.Concurrent;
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

        internal bool IsInlineImage => Mime is "image/png" or "image/jpeg" or "image/gif" or "image/webp";

        internal string LocalFileReference() => "Local file attachment (name and path): " +
            JsonSerializer.Serialize(new { name = Name, path = Path });
    }

    public sealed class ConversationMessage
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Role { get; set; }
        public string Text { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string FeedbackTurnId { get; set; }
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string SubmittedFeedback { get; set; }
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
        public string DesktopLastTurnId { get; set; }
        public string DesktopLastTurnStatus { get; set; }
        public string DesktopActualModel { get; set; }
        public string DesktopActualReasoningEffort { get; set; }
        public string DesktopSettingsWarning { get; set; }
        public string ThreadId { get; set; }
        public string RegisteredIdentity { get; set; }
        public string TaskId { get; set; }
        // Associated discussions do not claim or change the card's active owner.
        public string LinkedTaskId { get; set; }
        public bool FollowUpNeedsSignOff { get; set; }
        public List<string> PreviousTaskIds { get; set; } = new();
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
        public ManagedDelegation Delegation { get; set; }
        public List<AntigravityTaskObservation> AntigravityTaskUsage { get; set; } = new();
        public List<ClaudeUsageObservation> ClaudeUsage { get; set; } = new();

        internal string RegistrationName => RegistrationPrefix + Id;

        internal static bool IsRegistrationName(string name) =>
            name != null && name.StartsWith(RegistrationPrefix, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(name.AsSpan(RegistrationPrefix.Length), "N", out _);
    }

    public sealed class ConversationStore
    {
        private sealed record FileStamp(long Length, DateTime Created, DateTime Modified);
        private sealed record CachedMetadata(FileStamp Stamp, ListEntry Entry);
        private static readonly ConcurrentDictionary<string, CachedMetadata> Metadata = new(StringComparer.OrdinalIgnoreCase);

        private sealed class ListEntry
        {
            public string Id { get; init; }
            public string ProjectId { get; init; }
            public string ProjectName { get; init; }
            public string WorkingDirectory { get; init; }
            public string ProfileId { get; init; }
            public string Provider { get; init; } = "codex";
            public string Model { get; init; }
            public string Effort { get; init; }
            public string ThreadId { get; init; }
            public string RegisteredIdentity { get; init; }
            public string TaskId { get; init; }
            public string LinkedTaskId { get; init; }
            public List<string> PreviousTaskIds { get; init; }
            public string Title { get; init; } = "New conversation";
            public DateTime UpdatedUtc { get; init; }
            public Dictionary<string, JsonElement> TokenUsage { get; init; }
            public ManagedDelegation Delegation { get; init; }

            public ConversationSession ToChooserItem() => new()
            {
                Id = Id, ProjectId = ProjectId, ProjectName = ProjectName, WorkingDirectory = WorkingDirectory, ProfileId = ProfileId, Provider = Provider,
                ThreadId = ThreadId, Model = Model, Effort = Effort, RegisteredIdentity = RegisteredIdentity,
                TaskId = TaskId, LinkedTaskId = LinkedTaskId, Title = Title, UpdatedUtc = UpdatedUtc,
                PreviousTaskIds = PreviousTaskIds == null ? new() : new(PreviousTaskIds),
                TokenUsage = TokenUsage == null ? null : new(TokenUsage), Delegation = Delegation
            };
        }

        private readonly object _gate = new();
        private readonly ConversationHistoryService _history;
        public string Root { get; }
        public string AttachmentRoot { get; }
        private string FileAttachmentRoot { get; }

        public ConversationStore(string root = null, TaskDatabase historyDatabase = null)
        {
            if (historyDatabase != null) _history = new ConversationHistoryService(historyDatabase);
            Root = System.IO.Path.GetFullPath(root ?? System.IO.Path.Combine(CodexEdition.LocalRoot, "Conversations"));
            AttachmentRoot = System.IO.Path.Combine(Root, "attachments");
            FileAttachmentRoot = System.IO.Path.Combine(Root, "files");
            Directory.CreateDirectory(AttachmentRoot);
        }

        private string LockPath(string key)
        {
            string name = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
            return System.IO.Path.Combine(Root, name + ".lock");
        }

        // OS handles are released after process exit. Lock stable native and task identities too.
        private FileStream AcquireKey(string key) =>
            new(LockPath(key), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        public FileStream AcquireNativeThreadOwnership(string threadId, string provider = "codex")
        {
            try { return AcquireKey(NativeThreadKey(threadId, provider)); }
            catch (IOException) { throw new InvalidOperationException("This native thread is already owned by another session."); }
        }

        private static string TaskOwnershipKey(string projectId, string taskId) => "task:" + projectId.ToUpperInvariant() + ":" + taskId.ToUpperInvariant();

        private static string NativeThreadKey(string threadId, string provider) =>
            provider == "antigravity" ? "native:antigravity:" + threadId : "native:" + threadId;

        public FileStream AcquireTaskOwnership(string projectId, string taskId)
        {
            try { return AcquireKey(TaskOwnershipKey(projectId, taskId)); }
            catch (IOException) { throw new InvalidOperationException("A conversation still owns this task. Finish or stop its work and close it before handing off."); }
        }

        // Switching assignments releases the completed card's lock while retaining the thread writer.
        internal void ReleaseTaskOwnership(List<FileStream> ownership, string projectId, string taskId)
        {
            var path = LockPath(TaskOwnershipKey(projectId, taskId));
            var handle = ownership.Find(item => string.Equals(item.Name, path, StringComparison.OrdinalIgnoreCase));
            if (handle == null) return;
            ownership.Remove(handle);
            handle.Dispose();
        }

        internal void EnsureTaskOwnership(List<FileStream> ownership, string projectId, string taskId)
        {
            var path = LockPath(TaskOwnershipKey(projectId, taskId));
            if (!ownership.Any(item => string.Equals(item.Name, path, StringComparison.OrdinalIgnoreCase)))
                ownership.Add(AcquireTaskOwnership(projectId, taskId));
        }

        public List<FileStream> AcquireOwnership(ConversationSession session, bool includeTask = true)
        {
            if (!Guid.TryParseExact(session.Id, "N", out _)) throw new ArgumentException("Invalid conversation ID.");
            var keys = new List<string> { "conversation:" + session.Id };
            if (!string.IsNullOrWhiteSpace(session.ThreadId)) keys.Add(NativeThreadKey(session.ThreadId, session.Provider));
            if (includeTask && !string.IsNullOrWhiteSpace(session.TaskId)) keys.Add(TaskOwnershipKey(session.ProjectId, session.TaskId));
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
                using (var stream = File.Create(temporary)) JsonSerializer.Serialize(stream, session);
                File.Move(temporary, path, overwrite: true);
                Metadata.TryRemove(path, out _);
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
            using var stream = OpenSavedFile(System.IO.Path.Combine(Root, id + ".json"));
            var session = JsonSerializer.Deserialize<ConversationSession>(stream);
            if (session?.ProjectId != projectId) throw new InvalidOperationException("Conversation belongs to another project.");
            return session;
        }


        private static FileStream OpenSavedFile(string path) =>
            new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

        private static FileStamp ReadStamp(string path)
        {
            var info = new FileInfo(path);
            return new(info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc);
        }

        // A chooser projection deliberately carries no transcript. Load the selected ID to open it.
        internal List<ConversationSession> ListMetadata(string projectId, int limit = 100)
        {
            var result = new List<ListEntry>();
            foreach (string path in Directory.EnumerateFiles(Root, "*.json"))
            {
                try
                {
                    var entry = ReadMetadata(path);
                    if (entry != null && entry.ProjectId == projectId) result.Add(entry);
                }
                catch (Exception error) when (error is IOException || error is JsonException || error is UnauthorizedAccessException)
                {
                    Metadata.TryRemove(path, out _);
                }
            }
            return result.OrderByDescending(entry => entry.UpdatedUtc).Take(limit).Select(entry => entry.ToChooserItem()).ToList();
        }

        internal ConversationSession LoadMetadata(string id, string projectId)
        {
            if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid conversation ID.");
            var entry = ReadMetadata(System.IO.Path.Combine(Root, id + ".json"));
            if (entry == null || entry.ProjectId != projectId) throw new InvalidOperationException("Saved conversation metadata is unavailable for this project.");
            return entry.ToChooserItem();
        }

        private static ListEntry ReadMetadata(string path)
        {
            var stamp = ReadStamp(path);
            if (Metadata.TryGetValue(path, out var cached) && cached.Stamp == stamp) return cached.Entry;
            using var stream = OpenSavedFile(path);
            var entry = JsonSerializer.Deserialize<ListEntry>(stream);
            if (entry == null || !Guid.TryParseExact(entry.Id, "N", out _) ||
                !string.Equals(System.IO.Path.GetFileNameWithoutExtension(path), entry.Id, StringComparison.OrdinalIgnoreCase) ||
                ReadStamp(path) != stamp) return null;
            Metadata[path] = new CachedMetadata(stamp, entry);
            return entry;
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
            using var upload = BeginAttachment(name);
            upload.Stream.Write(bytes);
            return upload.Complete();
        }

        internal ConversationAttachmentUpload BeginAttachment(string name)
            => new(AttachmentRoot, FileAttachmentRoot, name);

        public bool OwnsAttachment(ConversationAttachment attachment)
        {
            if (attachment?.Path == null) return false;
            string path = System.IO.Path.GetFullPath(attachment.Path);
            string folder = System.IO.Path.GetDirectoryName(path);
            string root = attachment.IsInlineImage ? AttachmentRoot : FileAttachmentRoot;
            return string.Equals(folder, System.IO.Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase) && File.Exists(path);
        }
    }
}
