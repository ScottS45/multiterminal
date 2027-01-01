using System;
using System.Collections.Generic;

namespace MultiTerminal.Conversation
{
    public sealed record ClaudeModelTokenCounts(long UncachedInput, long CacheReadInput, long CacheCreationInput, long Output);

    public sealed record ClaudeUsageObservation(string TaskId, DateTimeOffset StartedUtc, long ElapsedMs,
        string NativeSessionId, string ResultId, string MessageId, string Status, bool? IsError,
        Dictionary<string, ClaudeModelTokenCounts> Models)
    {
        internal static bool Record(ConversationSession conversation, string taskId, DateTimeOffset started,
            TimeSpan elapsed, IReadOnlyList<ClaudeResultUsage> results)
        {
            conversation.ClaudeUsage ??= new();
            var models = new Dictionary<string, ClaudeModelTokenCounts>(StringComparer.Ordinal);
            var result = results.Count == 1 ? results[0] : null;
            if (result != null && !string.IsNullOrEmpty(result.NativeSessionId) && !string.IsNullOrEmpty(result.ResultId)
                && conversation.ClaudeUsage.Exists(row => row.NativeSessionId == result.NativeSessionId
                    && row.ResultId == result.ResultId))
                return false;

            // Each invocation has one terminal result. Extra terminal packets are ambiguous.
            var status = result?.ModelUsageStatus ?? (results.Count == 0 ? "no-result" : "ambiguous");
            if (status == "available")
            {
                foreach (var (model, usage) in result.Models)
                {
                    models.Add(model, new(usage.GetProperty("inputTokens").GetInt64(),
                        usage.GetProperty("cacheReadInputTokens").GetInt64(),
                        usage.GetProperty("cacheCreationInputTokens").GetInt64(),
                        usage.GetProperty("outputTokens").GetInt64()));
                }
            }

            conversation.ClaudeUsage.Add(new(taskId, started, (long)elapsed.TotalMilliseconds, result?.NativeSessionId,
                result?.ResultId, result?.MessageId, status, result?.IsError, models));
            return true;
        }
    }
}
