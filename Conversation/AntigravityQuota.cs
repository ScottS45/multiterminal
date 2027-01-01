using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    internal static class AntigravityQuota
    {
        internal sealed record Bucket(string Id, string Name, string Window, double RemainingFraction, DateTimeOffset? ResetTime);
        internal sealed record Group(string Name, string Description, Bucket[] Buckets);
        internal sealed record Snapshot(DateTimeOffset ObservedAt, Group[] Groups);
        private static readonly object Gate = new();
        private static Snapshot _cached;
        private static Task<Snapshot> _pending;
        private static DateTimeOffset _lastAttempt;
        private static Exception _lastError;
        private static readonly TimeSpan CacheAge = TimeSpan.FromSeconds(30);

        internal static Task<Snapshot> ReadAsync(bool fresh = false)
        {
            lock (Gate)
            {
                if (_pending != null) return _pending;
                if (!fresh && DateTimeOffset.UtcNow - _lastAttempt < CacheAge)
                    return _lastError == null ? Task.FromResult(_cached) : Task.FromException<Snapshot>(_lastError);
                _lastAttempt = DateTimeOffset.UtcNow;
                return _pending = FetchAndCacheAsync();
            }
        }

        private static async Task<Snapshot> FetchAndCacheAsync()
        {
            // Yield before taking Gate again, even when process startup fails synchronously.
            await Task.Yield();
            try
            {
                var result = await FetchAsync().ConfigureAwait(false);
                lock (Gate) { _cached = result; _lastError = null; }
                return result;
            }
            catch (Exception error)
            {
                lock (Gate) _lastError = error;
                throw;
            }
            finally { lock (Gate) _pending = null; }
        }

        private static async Task<Snapshot> FetchAsync()
        {
            AntigravityConversationClient.CheckSubscriptionSettings();
            var start = new ProcessStartInfo(AntigravityConversationClient.FindBinary())
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            start.ArgumentList.Add("usage");
            start.ArgumentList.Add("--json");
            start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            foreach (string name in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "ANTHROPIC_API_KEY", "GOOGLE_GENAI_USE_VERTEXAI", "GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_CLOUD_PROJECT", "GOOGLE_CLOUD_LOCATION" })
                start.Environment.Remove(name);
            foreach (string name in start.Environment.Keys.ToArray())
                if (name.StartsWith("AGY_LLM_GATEWAY_", StringComparison.OrdinalIgnoreCase)) start.Environment.Remove(name);
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Antigravity usage.");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { try { process.Kill(true); } catch (InvalidOperationException) { } throw; }
            string json = await output.ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            if (process.ExitCode != 0) throw new InvalidOperationException("Antigravity usage command failed.");
            return Parse(json);
        }

        internal static Snapshot Parse(string json)
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.TryGetProperty("quotas", out var wrapper)) root = wrapper;
            if (Text(root, "status") != "SUCCESS" || !root.TryGetProperty("command", out var command) ||
                Text(command, "name") != "usage" || !command.TryGetProperty("data", out var data) ||
                !data.TryGetProperty("groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Antigravity usage response is unavailable or unrecognized.");
            var result = new List<Group>();
            foreach (var group in groups.EnumerateArray())
            {
                string name = Text(group, "name");
                if (name == null || !group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array) continue;
                var parsed = new List<Bucket>();
                foreach (var bucket in buckets.EnumerateArray())
                {
                    if (!bucket.TryGetProperty("remaining_fraction", out var fraction) || !fraction.TryGetDouble(out var remaining) ||
                        !double.IsFinite(remaining) || remaining < 0 || remaining > 1) continue;
                    DateTimeOffset? reset = DateTimeOffset.TryParse(Text(bucket, "reset_time"), out var time) ? time : null;
                    parsed.Add(new Bucket(Text(bucket, "id"), Text(bucket, "name"), Text(bucket, "window"), remaining, reset));
                }
                if (parsed.Count > 0) result.Add(new Group(name, Text(group, "description"), parsed.ToArray()));
            }
            if (result.Count == 0) throw new InvalidDataException("Antigravity usage contained no recognized quota buckets.");
            return new Snapshot(DateTimeOffset.UtcNow, result.ToArray());
        }

        private static string Text(JsonElement value, string key) => value.ValueKind == JsonValueKind.Object &&
            value.TryGetProperty(key, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;
    }
}
