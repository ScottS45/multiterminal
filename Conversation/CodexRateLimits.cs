using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    /// <summary>Shares the native account read and sparse rate-limit notifications across open conversations.</summary>
    internal static class CodexRateLimits
    {
        private static readonly object Gate = new();
        private static readonly Dictionary<string, JsonObject> Snapshots = new(StringComparer.Ordinal);
        private static string _readStatus = "not-read";
        internal static string ReadStatus { get { lock (Gate) return _readStatus; } }
        private static Task _refresh;
        private static DateTime _lastAttemptUtc;
        internal static event Action Changed;

        internal static void Update(JsonElement value)
        {
            if (value.ValueKind != JsonValueKind.Object || JsonNode.Parse(value.GetRawText()) is not JsonObject incoming) return;
            lock (Gate)
            {
                MergeSnapshot(incoming);
                if (ContainsReportedWindow(incoming)) _readStatus = "reported";
            }
            Changed?.Invoke();
        }

        internal static Task RefreshAsync(string binary, CodexConversationClient connectedClient = null)
        {
            // Multiple panes can request the same account. Reuse an existing connection where available.
            lock (Gate)
            {
                // Do not retry an unavailable account endpoint on every panel opening.
                // A later native notification can restore the reported state.
                if (_readStatus is "unavailable" or "timeout" or "failed") return Task.CompletedTask;
                if (_refresh?.IsCompleted == false || DateTime.UtcNow - _lastAttemptUtc < TimeSpan.FromMinutes(1))
                    return _refresh ?? Task.CompletedTask;
                _lastAttemptUtc = DateTime.UtcNow;
                return _refresh = Task.Run(async () =>
                {
                    try
                    {
                        var response = connectedClient == null
                            ? await CodexConversationClient.ReadAccountLimitsAsync(binary).ConfigureAwait(false)
                            : await connectedClient.RequestAsync("account/rateLimits/read", new { })
                                .WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
                        UpdateFromRead(response);
                    }
                    catch (Exception error) when (error is TimeoutException || error is InvalidOperationException ||
                        error is System.IO.IOException || error is System.ComponentModel.Win32Exception || error is UnauthorizedAccessException ||
                        error is OperationCanceledException || error is JsonException)
                    {
                        lock (Gate) _readStatus = error is TimeoutException ? "timeout" : "failed";
                        Changed?.Invoke();
                    }
                });
            }
        }

        internal static void UpdateFromRead(JsonElement result)
        {
            if (result.ValueKind != JsonValueKind.Object) return;
            lock (Gate)
            {
                bool found = false;
                bool reported = false;
                if (result.TryGetProperty("rateLimitsByLimitId", out var many) && many.ValueKind == JsonValueKind.Object)
                    foreach (var bucket in many.EnumerateObject())
                        if (bucket.Value.ValueKind == JsonValueKind.Object && JsonNode.Parse(bucket.Value.GetRawText()) is JsonObject snapshot)
                        {
                            MergeSnapshot(snapshot, bucket.Name);
                            found = true;
                            reported |= ContainsReportedWindow(snapshot);
                        }
                if (!found && result.TryGetProperty("rateLimits", out var single) && single.ValueKind == JsonValueKind.Object &&
                    JsonNode.Parse(single.GetRawText()) is JsonObject primary)
                {
                    MergeSnapshot(primary);
                    reported = ContainsReportedWindow(primary);
                }

                _readStatus = reported ? "reported" : "unavailable";
            }
            Changed?.Invoke();
        }

        private static void MergeSnapshot(JsonObject incoming, string key = null)
        {
            string id = key ?? incoming["limitId"]?.GetValue<string>() ?? "";
            if (key != null) incoming["limitId"] = key;
            if (!Snapshots.TryGetValue(id, out var current)) Snapshots[id] = current = new JsonObject();
            Merge(current, incoming);

        }

        // Native updates are sparse: null means unavailable, not a command to erase prior data.
        private static void Merge(JsonObject target, JsonObject incoming)
        {
            foreach (var field in incoming)
            {
                if (field.Value == null) continue;
                if (field.Value is JsonObject source && target[field.Key] is JsonObject existing) Merge(existing, source);
                else target[field.Key] = field.Value.DeepClone();
            }
        }

        private static bool ContainsReportedWindow(JsonObject snapshot) =>
            HasReportedPercent(snapshot["primary"]) || HasReportedPercent(snapshot["secondary"]);

        private static bool HasReportedPercent(JsonNode window) =>
            window is JsonObject details && details["usedPercent"] is JsonValue percentage &&
            percentage.TryGetValue(out double value) && double.IsFinite(value) && value >= 0;

        internal static JsonElement[] Current()
        {
            lock (Gate) return Snapshots.Values.Select(value => JsonSerializer.SerializeToElement(value)).ToArray();
        }
    }
}
