using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MultiTerminal.Conversation
{
    /// <summary>Reads native response usage only for a saved thread and its explicit descendants.</summary>
    internal static class NativeUsageReader
    {
        private static readonly object HeaderGate = new();
        private static readonly Dictionary<string, FileInfoEntry> HeaderCache = new(StringComparer.OrdinalIgnoreCase);
        internal sealed record RolloutStamp(long Length, DateTime Created, DateTime Modified);
        internal sealed class Breakdown
        {
            public string Model { get; set; }
            public string Effort { get; set; }
            public string Tier { get; set; }
            public long Input { get; set; }
            public long Cached { get; set; }
            public long Output { get; set; }
            public long Reasoning { get; set; }
            public int Responses { get; set; }
        }
        internal sealed class Row
        {
            public string Id { get; set; }
            public string Parent { get; set; }
            public string Kind { get; set; }
            public string Name { get; set; }
            public string Model { get; set; }
            public string Effort { get; set; }
            public string Tier { get; set; }
            public string Started { get; set; }
            public long Input { get; set; }
            public long Cached { get; set; }
            public long Output { get; set; }
            public long Reasoning { get; set; }
            public int Responses { get; set; }
            public int Inherited { get; set; }
            public int MissingIds { get; set; }
            public int Duplicates { get; set; }
            public int InvalidRecords { get; set; }
            public NativeRolloutActivity Activity { get; } = new();
            public List<Breakdown> Groups { get; set; } = new();
        }

        internal sealed class Snapshot
        {
            public List<Row> Threads { get; set; } = new();
            public int UnreadableFiles { get; set; }
            public bool RootFound { get; set; }
            internal Dictionary<string, RolloutStamp> Sources { get; } = new(StringComparer.OrdinalIgnoreCase);
            internal string RootId { get; set; }
        }

        private sealed class FileInfoEntry
        {
            public string Id { get; set; }
            public string Parent { get; set; }
            public string Kind { get; set; }
            public string Name { get; set; }
            public string Path { get; set; }
            public string Started { get; set; }
            public RolloutStamp Stamp { get; set; }
        }

        internal static string Text(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        internal static JsonElement Object(JsonElement e, string key) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : default;
        internal static bool Number(JsonElement e, string key, out long number)
        {
            number = 0;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) &&
                v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out number) && number >= 0;
        }
        private static bool ValidId(string value) => Guid.TryParseExact(value, "D", out _);

        internal static Snapshot Read(string rootId, IEnumerable<string> folders, bool includeUsage = true, Snapshot previous = null)
        {
            var result = new Snapshot { RootId = rootId };
            if (!ValidId(rootId)) return result;
            var files = new Dictionary<string, FileInfoEntry>(StringComparer.OrdinalIgnoreCase);
            var additionalPaths = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            var stamps = new Dictionary<string, RolloutStamp>(StringComparer.OrdinalIgnoreCase);
            void AddFile(FileInfoEntry entry)
            {
                if (files.TryAdd(entry.Id, entry)) return;
                var original = files[entry.Id];
                if (!string.Equals(original.Parent, entry.Parent, StringComparison.OrdinalIgnoreCase) || original.Kind != entry.Kind)
                {
                    result.UnreadableFiles++;
                    return;
                }
                if (!additionalPaths.TryGetValue(entry.Id, out var paths)) additionalPaths[entry.Id] = paths = new List<string>();
                if (entry.Started != null && (original.Started == null || string.CompareOrdinal(entry.Started, original.Started) < 0))
                {
                    files[entry.Id] = entry;
                    paths.Add(original.Path);
                }
                else paths.Add(entry.Path);
            }
            foreach (string folder in folders.Where(Directory.Exists))
            {
                try
                {
                    foreach (string path in Directory.EnumerateFiles(folder, "rollout-*.jsonl", SearchOption.AllDirectories))
                    {
                        try
                        {
                            if (stamps.ContainsKey(path)) continue;
                            var info = new FileInfo(path);
                            var stamp = new RolloutStamp(info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc);
                            stamps.Add(path, stamp);
                            FileInfoEntry cached;
                            lock (HeaderGate) HeaderCache.TryGetValue(path, out cached);
                            if (cached?.Stamp == stamp)
                            {
                                AddFile(cached);
                                continue;
                            }
                            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                            using var reader = new StreamReader(stream);
                            string header = reader.ReadLine();
                            if (header == null) continue;
                            using var doc = JsonDocument.Parse(header);
                            if (Text(doc.RootElement, "type") != "session_meta") continue;
                            var meta = Object(doc.RootElement, "payload");
                            string id = Text(meta, "id");
                            if (!ValidId(id)) continue;
                            var source = Object(Object(meta, "source"), "subagent");
                            var spawn = Object(source, "thread_spawn");
                            string forkParent = Text(meta, "forked_from_id");
                            string parent = Text(meta, "parent_thread_id") ?? Text(spawn, "parent_thread_id") ?? forkParent;
                            bool guardian = Text(meta, "thread_source") == "guardian_review" || Text(source, "other") == "guardian";
                            var entry = new FileInfoEntry
                            {
                                Id = id, Parent = parent, Path = path, Started = Text(meta, "timestamp"), Stamp = stamp,
                                Kind = guardian ? "safety-review" : source.ValueKind == JsonValueKind.Object ? "subagent" : forkParent != null ? "fork" : "descendant",
                                Name = guardian ? "Automatic safety review" : Text(meta, "agent_nickname") ?? Text(spawn, "agent_nickname") ?? Text(meta, "agent_role") ?? "Codex descendant"
                            };
                            lock (HeaderGate) HeaderCache[path] = entry;
                            AddFile(entry);
                        }
                        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException || error is JsonException) { result.UnreadableFiles++; }
                    }
                }
                catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { result.UnreadableFiles++; }
            }
            result.RootFound = files.ContainsKey(rootId);
            var selected = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { rootId };
            bool changed;
            do
            {
                changed = false;
                foreach (var file in files.Values)
                    if (file.Parent != null && selected.Contains(file.Parent) && selected.Add(file.Id)) changed = true;
            } while (changed);
            if (includeUsage)
            {
                foreach (var file in files.Values.Where(f => selected.Contains(f.Id)))
                {
                    result.Sources.Add(file.Path, stamps[file.Path]);
                    if (additionalPaths.TryGetValue(file.Id, out var extra))
                        foreach (string path in extra) result.Sources.Add(path, stamps[path]);
                }
                // Reconcile the file inventory before reusing counts so new children and replaced rollouts invalidate the scan.
                if (previous?.RootId == rootId && result.RootFound && result.UnreadableFiles == 0 && previous.UnreadableFiles == 0 &&
                    result.Sources.Count == previous.Sources.Count &&
                    result.Sources.All(pair => previous.Sources.TryGetValue(pair.Key, out var stamp) && stamp == pair.Value))
                    return previous;
            }
            var responseIds = new Dictionary<string, (Row Owner, Breakdown Group, long Input, long Cached, long Output, long Reasoning)>(StringComparer.Ordinal);
            foreach (var file in files.Values.Where(f => selected.Contains(f.Id)).OrderBy(f => f.Started, StringComparer.Ordinal).ThenBy(f => f.Id, StringComparer.Ordinal))
            {
                var row = new Row { Id = file.Id, Parent = file.Parent, Kind = file.Id.Equals(rootId, StringComparison.OrdinalIgnoreCase) ? "conversation" : file.Kind, Name = file.Id.Equals(rootId, StringComparison.OrdinalIgnoreCase) ? "This conversation" : file.Name, Started = file.Started };
                if (!includeUsage) { result.Threads.Add(row); continue; }
                var paths = new List<string> { file.Path };
                if (additionalPaths.TryGetValue(file.Id, out var extra)) paths.AddRange(extra);
                foreach (string path in paths.OrderBy(p => Path.GetFileName(p), StringComparer.Ordinal))
                {
                  try
                  {
                    // A resumed file may omit earlier settings; do not assign them to its responses by guess.
                    row.Model = null; row.Effort = null; row.Tier = null;
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(stream);
                    string line;
                    int lineNumber = 0;
                    while ((line = reader.ReadLine()) != null)
                    {
                        lineNumber++;
                        if (!line.Contains("\"token_usage_record\"", StringComparison.Ordinal) && !line.Contains("\"thread_settings_applied\"", StringComparison.Ordinal) &&
                            !line.Contains("\"turn_context\"", StringComparison.Ordinal) &&
                            !(line.Contains("\"response_item\"", StringComparison.Ordinal) && line.Contains("\"call_id\"", StringComparison.Ordinal)) &&
                            !(line.Contains("\"item_completed\"", StringComparison.Ordinal) &&
                              (line.Contains("\"CommandExecution\"", StringComparison.Ordinal) || line.Contains("\"ContextCompaction\"", StringComparison.Ordinal))) &&
                            !line.Contains("\"task_complete\"", StringComparison.Ordinal) &&
                            !line.Contains("\"turn_aborted\"", StringComparison.Ordinal) && !line.Contains("approval_request", StringComparison.Ordinal)) continue;
                        JsonDocument doc;
                        try { doc = JsonDocument.Parse(line); } catch (JsonException) { continue; }
                        using (doc)
                        {
                            var root = doc.RootElement; var payload = Object(root, "payload"); string type = Text(root, "type");
                            if (type is "event_msg" or "response_item")
                                row.Activity.Observe(type, payload, row.Id, row.Kind == "conversation" && file.Parent == null, path, lineNumber);
                            if (type == "turn_context" && payload.ValueKind == JsonValueKind.Object)
                            {
                                if (payload.TryGetProperty("model", out _)) row.Model = Text(payload, "model");
                                if (payload.TryGetProperty("effort", out _)) row.Effort = Text(payload, "effort");
                            }
                            else if (type == "event_msg" && Text(payload, "type") == "thread_settings_applied")
                            {
                                var settings = Object(payload, "thread_settings");
                                if (settings.ValueKind == JsonValueKind.Object)
                                {
                                    if (settings.TryGetProperty("model", out _)) row.Model = Text(settings, "model");
                                    if (settings.TryGetProperty("reasoning_effort", out _)) row.Effort = Text(settings, "reasoning_effort");
                                    if (settings.TryGetProperty("service_tier", out _)) row.Tier = Text(settings, "service_tier");
                                }
                            }
                            else if (type == "token_usage_record")
                            {
                                string owner = Text(payload, "thread_id"); string id = Text(payload, "response_id");
                                if (string.IsNullOrWhiteSpace(owner)) { row.MissingIds++; continue; }
                                if (!string.Equals(owner, file.Id, StringComparison.OrdinalIgnoreCase)) { row.Inherited++; continue; }
                                if (string.IsNullOrWhiteSpace(id)) { row.MissingIds++; continue; }
                                var usage = Object(payload, "usage");
                                if (!Number(usage, "input_tokens", out long input) || !Number(usage, "cached_input_tokens", out long cached) ||
                                    !Number(usage, "output_tokens", out long output) || !Number(usage, "reasoning_output_tokens", out long reasoning) ||
                                    cached > input || reasoning > output) { row.InvalidRecords++; continue; }
                                if (responseIds.TryGetValue(id, out var prior))
                                {
                                    row.Duplicates++;
                                    if (!ReferenceEquals(prior.Owner, row)) continue;
                                    if (prior.Input == input && prior.Cached == cached && prior.Output == output && prior.Reasoning == reasoning) continue;
                                    row.Input -= prior.Input; row.Cached -= prior.Cached; row.Output -= prior.Output; row.Reasoning -= prior.Reasoning; row.Responses--;
                                    prior.Group.Input -= prior.Input; prior.Group.Cached -= prior.Cached; prior.Group.Output -= prior.Output; prior.Group.Reasoning -= prior.Reasoning; prior.Group.Responses--;
                                }
                                var group = row.Groups.FirstOrDefault(g => g.Model == row.Model && g.Effort == row.Effort && g.Tier == row.Tier);
                                if (group == null) { group = new Breakdown { Model = row.Model, Effort = row.Effort, Tier = row.Tier }; row.Groups.Add(group); }
                                group.Input += input; group.Cached += cached; group.Output += output; group.Reasoning += reasoning; group.Responses++;
                                row.Input += input; row.Cached += cached; row.Output += output; row.Reasoning += reasoning; row.Responses++;
                                responseIds[id] = (row, group, input, cached, output, reasoning);
                            }
                        }
                    }
                  }
                  catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { result.UnreadableFiles++; }
                }
                row.Groups.RemoveAll(group => group.Responses == 0);
                row.Activity.ReleaseScanState();
                result.Threads.Add(row);
            }
            return result;
        }
    }
}
