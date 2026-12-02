using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MultiTerminal.Conversation;

namespace MultiTerminal.Services
{
    /// <summary>Projects saved conversation text into the existing local session-history search.</summary>
    public sealed class ConversationHistoryService
    {
        private static readonly object IndexGate = new();
        private readonly TaskDatabase _database;
        private readonly Dictionary<string, string> _indexed = new();

        public ConversationHistoryService(TaskDatabase database)
        {
            _database = database ?? throw new ArgumentNullException(nameof(database));
        }

        public void IndexSavedConversation(string sourcePath)
        {
            // Re-read the committed JSON under a shared index gate so concurrent saves
            // cannot publish an older in-memory snapshot after a newer one.
            lock (IndexGate)
            {
                var session = JsonSerializer.Deserialize<ConversationSession>(File.ReadAllText(sourcePath));
                if (session == null || !Guid.TryParseExact(session.Id, "N", out _))
                    throw new InvalidDataException("Invalid saved conversation.");

                string sessionId = "conversation:" + session.Id;
                string agent = string.IsNullOrWhiteSpace(session.ProfileId) ? session.Provider ?? "conversation" : session.ProfileId;
                var messages = new List<SessionMessageRecord>();
                foreach (var message in session.Messages ?? new List<ConversationMessage>())
                {
                    if (message == null || (message.Role != "user" && message.Role != "assistant") || string.IsNullOrWhiteSpace(message.Text)) continue;
                    messages.Add(new SessionMessageRecord
                    {
                        SessionId = sessionId,
                        TaskId = session.TaskId,
                        AgentName = agent,
                        MessageIndex = messages.Count,
                        Role = message.Role,
                        Content = message.Text,
                        Timestamp = message.CreatedUtc.ToString("O")
                    });
                }

                string fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { session.ThreadId, session.TaskId, agent, session.WorkingDirectory, messages }))));
                if (_indexed.TryGetValue(sessionId, out string previous) && previous == fingerprint) return;

                var existing = _database.GetSessionById(sessionId);
                _database.SaveSessionLineage(new SessionLineageRecord
                {
                    SessionId = sessionId,
                    ParentSessionId = existing?.ParentSessionId,
                    TaskId = session.TaskId,
                    AgentName = agent,
                    SessionType = "conversation",
                    SessionFilePath = Path.GetFullPath(sourcePath),
                    ProjectPath = session.WorkingDirectory,
                    StartedAt = messages.FirstOrDefault()?.Timestamp ?? session.UpdatedUtc.ToString("O"),
                    CreatedAt = existing?.CreatedAt ?? session.UpdatedUtc.ToString("O"),
                    // Imported is a transcript state, not a verified knowledge or summary claim.
                    ProcessingStatus = "imported"
                });
                _database.SaveSessionMessages(sessionId, messages);
                if (session.Provider == "codex" && Guid.TryParse(session.ThreadId, out var nativeId))
                {
                    string nativeSessionId = nativeId.ToString("D");
                    var native = _database.GetSessionById(nativeSessionId);
                    // Never overwrite a record imported by another source or duplicate its messages.
                    if (native == null || native.SessionType == "codex-conversation")
                    {
                        _database.SaveSessionLineage(new SessionLineageRecord
                        {
                            SessionId = nativeSessionId,
                            ParentSessionId = native?.ParentSessionId,
                            TaskId = session.TaskId ?? native?.TaskId,
                            AgentName = agent,
                            SessionType = "codex-conversation",
                            SessionFilePath = native?.SessionFilePath,
                            ProjectPath = session.WorkingDirectory ?? native?.ProjectPath,
                            StartedAt = native?.StartedAt ?? messages.FirstOrDefault()?.Timestamp ?? session.UpdatedUtc.ToString("O"),
                            CreatedAt = native?.CreatedAt ?? session.UpdatedUtc.ToString("O"),
                            ProcessingStatus = native?.ProcessingStatus ?? "complete",
                            Summary = native?.Summary,
                            EndedAt = native?.EndedAt,
                            IndexedAt = native?.IndexedAt,
                            SummarizedAt = native?.SummarizedAt
                        });
                    }
                }
                _indexed[sessionId] = fingerprint;
            }
        }
    }
}
