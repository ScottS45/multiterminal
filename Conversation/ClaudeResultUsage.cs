using System;
using System.Collections.Generic;
using System.Text.Json;

namespace MultiTerminal.Conversation
{
    // One provider result; aggregate and per-model usage describe the same work.
    public sealed class ClaudeResultUsage
    {
        public string ConversationId { get; private set; }
        public string ProjectId { get; private set; }
        public string TaskId { get; private set; }
        public string NativeSessionId { get; private set; }
        public string ResultId { get; private set; }
        public string MessageId { get; private set; }
        public string ModelUsageStatus { get; private set; }
        public IReadOnlyDictionary<string, JsonElement> Models { get; private set; }
        public bool? IsError { get; private set; }

        private static string Text(JsonElement root, string name) =>
            root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        public static ClaudeResultUsage FromResult(JsonElement root, ConversationSession session, string messageId)
        {
            var models = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            string status = "missing";
            if (root.TryGetProperty("modelUsage", out var usage))
            {
                status = "invalid";
                if (usage.ValueKind == JsonValueKind.Object)
                {
                    bool valid = true;
                    foreach (var model in usage.EnumerateObject())
                    {
                        if (string.IsNullOrWhiteSpace(model.Name) || model.Value.ValueKind != JsonValueKind.Object || models.ContainsKey(model.Name))
                        {
                            valid = false;
                            break;
                        }
                        foreach (string field in new[] { "inputTokens", "outputTokens", "cacheReadInputTokens", "cacheCreationInputTokens" })
                        {
                            if (!model.Value.TryGetProperty(field, out var token) || token.ValueKind != JsonValueKind.Number || !token.TryGetInt64(out long count) || count < 0)
                                valid = false;
                        }
                        models.Add(model.Name, model.Value.Clone());
                    }
                    if (valid && models.Count > 0) status = "available";
                    else models.Clear();
                }
            }
            bool? isError = null;
            if (root.TryGetProperty("is_error", out var error) && (error.ValueKind == JsonValueKind.True || error.ValueKind == JsonValueKind.False))
                isError = error.GetBoolean();
            return new ClaudeResultUsage
            {
                ConversationId = session.Id, ProjectId = session.ProjectId, TaskId = session.TaskId,
                NativeSessionId = Text(root, "session_id"), ResultId = Text(root, "uuid"), MessageId = messageId,
                ModelUsageStatus = status, Models = models, IsError = isError
            };
        }
    }
}
