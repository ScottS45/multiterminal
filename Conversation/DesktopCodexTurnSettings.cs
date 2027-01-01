using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    internal sealed record DesktopCodexTurnSettings(string Model, string Effort)
    {
        private const int MaxTailBytes = 8 * 1024 * 1024;

        // Only use the rollout path supplied by the native server for this thread.
        internal static Task<DesktopCodexTurnSettings> ReadAsync(string rolloutPath, string threadId, string turnId,
            string reroutedModel = null)
        {
            if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
                return Task.FromResult(new DesktopCodexTurnSettings(null, null));

            return Task.Run(() => Read(rolloutPath, threadId, turnId, reroutedModel));
        }

        private static DesktopCodexTurnSettings Read(string path, string threadId, string turnId, string reroutedModel)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) ||
                path.StartsWith(@"\\", StringComparison.Ordinal) ||
                !Path.GetFileName(path).StartsWith("rollout-", StringComparison.Ordinal) ||
                !path.EndsWith("-" + threadId + ".jsonl", StringComparison.OrdinalIgnoreCase))
                return new(reroutedModel, null);

            string contextModel = null, contextEffort = null, responseModel = null, responseEffort = null;
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // Completed turns are at the tail. Bound both allocation and scanning even on long-running threads.
                long length = stream.Length;
                var tail = new byte[(int)Math.Min(length, MaxTailBytes)];
                long start = length - tail.Length;
                stream.Position = start;
                stream.ReadExactly(tail);
                int lineStart = start == 0 ? 0 : Array.IndexOf(tail, (byte)'\n') + 1;
                if (start > 0 && lineStart == 0)
                    return new(reroutedModel, null);
                while (lineStart < tail.Length)
                {
                    int lineEnd = Array.IndexOf(tail, (byte)'\n', lineStart);
                    if (lineEnd < 0) break; // Rollout writes can still be in flight.
                    var line = tail.AsMemory(lineStart, lineEnd - lineStart);
                    lineStart = lineEnd + 1;
                    if (line.Span.IndexOf("\"turn_context\""u8) < 0 && line.Span.IndexOf("\"token_usage_record\""u8) < 0)
                        continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out var payload) ||
                            Text(payload, "turn_id") != turnId)
                            continue;
                        string owner = Text(payload, "thread_id");
                        if (owner != null && !string.Equals(owner, threadId, StringComparison.OrdinalIgnoreCase))
                            continue;

                        switch (Text(root, "type"))
                        {
                            case "turn_context":
                                contextModel = Text(payload, "model");
                                contextEffort = Text(payload, "effort");
                                break;
                            case "token_usage_record" when owner != null && Text(payload, "response_id") != null:
                                responseModel = Text(payload, "model");
                                responseEffort = Text(payload, "reasoning_effort");
                                break;
                        }
                    }
                    catch (JsonException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            // A native reroute or response receipt supersedes the model captured in turn_context.
            // Carry effort across sources only when their model agrees with the observed execution.
            string model = reroutedModel ?? responseModel ?? contextModel;
            string effort = (responseModel == model ? responseEffort : null) ??
                (contextModel == model ? contextEffort : null);
            return new(model, effort);
        }

        private static string Text(JsonElement item, string key) =>
            item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
                ? value.GetString() : null;
    }
}
