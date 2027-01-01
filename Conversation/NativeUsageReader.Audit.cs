using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace MultiTerminal.Conversation
{
    internal static partial class NativeUsageReader
    {
        internal sealed record AuditTokens(long Input, long Cached, long Output, long Reasoning);
        internal sealed record AuditReceipt(string Thread, string Response, string Turn, string RootTurn, DateTimeOffset Time,
            string Model, string Effort, string Tier, string WorkingDirectory, AuditTokens Usage, string Path, int Line);
        internal sealed record AuditCounter(string Thread, string Turn, DateTimeOffset Time, DateTimeOffset? PreviousTime,
            AuditTokens Total, AuditTokens Last, AuditTokens Delta, string State, long? ContextWindow);
        internal sealed record AuditTurn(string Thread, string Turn, string RootTurn, string ParentTurn, string Trigger,
            DateTimeOffset? Started, DateTimeOffset? Completed, long? DurationMs, bool FinalMessage);
        internal sealed record AuditTaskLink(string Thread, string Turn, string Task, string Project, string Evidence, DateTimeOffset Time);
        internal sealed record AuditReviewOperation(string Thread, string Turn, string Operation);
        internal sealed record AuditThread(string Id, string Parent, string Kind, string WorkingDirectory, string Started,
            int Inherited, int MissingIds, int Duplicates, int InvalidRecords);
        internal sealed record AuditSnapshot(AuditThread[] Threads, AuditReceipt[] Receipts, AuditCounter[] Counters,
            AuditTurn[] Turns, AuditTaskLink[] TaskLinks, AuditReviewOperation[] ReviewOperations,
            int SourceFiles, int UnreadableFiles, int Corrections, int ConflictingOwners);

        internal static AuditSnapshot ReadAudit(IEnumerable<string> folders, DateTimeOffset until)
        {
            // Read the complete source inventory so overlap and ownership are resolved before the caller applies its window.
            var audit = new AuditScan(until);
            var snapshot = ReadSnapshot(null, folders, true, null, audit);
            return new AuditSnapshot(
                snapshot.Threads.Select(row => new AuditThread(row.Id, row.Parent, row.Kind, row.WorkingDirectory, row.Started,
                    row.Inherited, row.MissingIds, row.Duplicates, row.InvalidRecords)).ToArray(),
                audit.Receipts.Values.ToArray(), audit.Counters.Values.ToArray(), audit.Turns.Values.ToArray(), audit.TaskLinks.Values.ToArray(),
                audit.ReviewOperations.ToArray(), snapshot.Sources.Count, snapshot.UnreadableFiles, audit.Corrections, audit.OwnerConflicts);
        }

        private static DateTimeOffset? AuditTime(JsonElement item, string key) =>
            DateTimeOffset.TryParse(Text(item, key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                ? time.ToUniversalTime() : null;

        private static AuditTokens ReadAuditTokens(JsonElement usage) =>
            Number(usage, "input_tokens", out var input) && Number(usage, "cached_input_tokens", out var cached) &&
            Number(usage, "output_tokens", out var output) && Number(usage, "reasoning_output_tokens", out var reasoning) &&
            cached <= input && reasoning <= output ? new AuditTokens(input, cached, output, reasoning) : null;

        private sealed class AuditScan
        {
            private readonly DateTimeOffset _until;
            internal readonly Dictionary<string, AuditReceipt> Receipts = new(StringComparer.Ordinal);
            internal readonly Dictionary<(string, DateTimeOffset, AuditTokens, AuditTokens), AuditCounter> Counters = new();
            internal readonly Dictionary<(string, string), AuditTurn> Turns = new();
            internal readonly Dictionary<(string, string), AuditTaskLink> TaskLinks = new();
            internal readonly HashSet<AuditReviewOperation> ReviewOperations = new();
            internal int Corrections { get; private set; }
            internal int OwnerConflicts { get; private set; }

            internal AuditScan(DateTimeOffset until) { _until = until; }

            internal static bool Watches(string line) =>
                line.Contains("\"session_meta\"", StringComparison.Ordinal) ||
                line.Contains("\"token_count\"", StringComparison.Ordinal) ||
                line.Contains("\"task_started\"", StringComparison.Ordinal) ||
                (line.Contains("\"item_completed\"", StringComparison.Ordinal) &&
                    (line.Contains("\"multiterminal\"", StringComparison.Ordinal) ||
                     line.Contains("\"UserMessage\"", StringComparison.Ordinal) ||
                     line.Contains("MultiTerminal assignment: ", StringComparison.Ordinal)));

            internal Segment Open(Row row, string path) => new(this, row, path);
            internal bool Includes(DateTimeOffset? time) => time != null && time <= _until;
            internal void CountCorrection() => Corrections++;
            internal void RejectConflictingOwner(string id) { Receipts.Remove(id); OwnerConflicts++; }

            internal sealed class Segment
            {
                private readonly AuditScan _audit;
                private readonly Row _row;
                private readonly string _path;
                private string _cwd;
                private string _turn;
                private AuditTokens _total;
                private DateTimeOffset? _previousTime;

                internal Segment(AuditScan audit, Row row, string path)
                {
                    _audit = audit;
                    _row = row;
                    _path = path;
                    _cwd = row.WorkingDirectory;
                }

                // Keep turns and counters as checks on response receipts. A copied cumulative baseline is never a receipt.
                internal void Observe(JsonElement root, JsonElement payload, string type)
                {
                    if (type == "session_meta" && string.Equals(Text(payload, "id"), _row.Id, StringComparison.OrdinalIgnoreCase))
                        _cwd = Text(payload, "cwd") ?? _cwd;
                    if (AuditTime(root, "timestamp") is not DateTimeOffset stamp || stamp > _audit._until) return;
                    string owner = Text(payload, "thread_id");
                    if (owner != null && !string.Equals(owner, _row.Id, StringComparison.OrdinalIgnoreCase)) return;
                    if (type == "turn_context")
                    {
                        _cwd = Text(payload, "cwd") ?? _cwd;
                        _turn = Text(payload, "turn_id") ?? _turn;
                        return;
                    }
                    if (type != "event_msg") return;
                    string kind = Text(payload, "type");
                    switch (kind)
                    {
                        case "thread_settings_applied":
                            _cwd = Text(Object(payload, "thread_settings"), "cwd") ?? _cwd;
                            break;
                        case "task_started":
                            _turn = Text(payload, "turn_id");
                            ObserveTurn(payload, stamp, false);
                            break;
                        case "task_complete":
                            ObserveTurn(payload, stamp, true);
                            break;
                        case "token_count":
                            ObserveCounter(payload, stamp);
                            break;
                        case "item_completed":
                            if (owner != null)
                            {
                                ObserveTaskLink(payload, stamp);
                                if (_row.Kind == "safety-review") ObserveReviewOperation(payload);
                            }
                            break;
                    }
                }

                private void ObserveReviewOperation(JsonElement payload)
                {
                    var item = Object(payload, "item");
                    string turn = Text(payload, "turn_id");
                    var content = Object(item, "content");
                    if (turn == null || Text(item, "type") != "UserMessage" || content.ValueKind != JsonValueKind.Array) return;
                    foreach (var block in content.EnumerateArray())
                    {
                        string message = Text(block, "text")?.TrimStart();
                        if (message?.StartsWith('{') != true) continue;
                        try
                        {
                            // Guardian ingress contains the tool and its arguments. Return only a fixed operation category.
                            using var request = JsonDocument.Parse(message);
                            var action = request.RootElement;
                            string operation = Text(action, "tool") switch
                            {
                                "mcp_tool_call" when Text(action, "server") != null && Text(action, "tool_name") != null => "MCP tool call",
                                "exec_command" when Object(action, "command").ValueKind != JsonValueKind.Undefined => "Shell command",
                                "apply_patch" when Object(action, "patch").ValueKind != JsonValueKind.Undefined => "Patch",
                                _ => null,
                            };
                            if (operation != null)
                                _audit.ReviewOperations.Add(new AuditReviewOperation(_row.Id, turn, operation));
                        }
                        catch (JsonException) { }
                    }
                }

                private void ObserveTaskLink(JsonElement payload, DateTimeOffset stamp)
                {
                    string turn = Text(payload, "turn_id");
                    var item = Object(payload, "item");
                    string id = Text(item, "id");
                    if (turn == null || id == null) return;
                    string type = Text(item, "type");
                    if (type == "McpToolCall" && Text(item, "server") == "multiterminal" && Text(item, "status") == "completed")
                    {
                        var args = Object(item, "arguments");
                        string task = Text(args, "taskId");
                        if (task == null) return;
                        string tool = Text(item, "tool"), status = Text(args, "status");
                        string expected = tool switch
                        {
                            "claim_task" => $"✅ Task {task} claimed by ",
                            "set_task_active" => $"✅ Task {task} set as active.",
                            "update_task_status" when status is "done" or "in_progress" => $"✅ Task {task} status updated to: {status}",
                            "update_task_summary" => $"✅ Summary/results updated for task {task}",
                            "update_task_continuation" => $"✅ Continuation notes updated for task {task}",
                            _ => null,
                        };
                        var response = Object(item, "result");
                        if (Object(response, "isError").ValueKind == JsonValueKind.True ||
                            Object(response, "is_error").ValueKind == JsonValueKind.True) return;
                        var result = Object(response, "content");
                        // Summary and continuation receipts include a terminal task ID. Match it exactly.
                        if (expected != null && result.ValueKind == JsonValueKind.Array &&
                            result.EnumerateArray().Any(block => Text(block, "text") is string text &&
                                (tool == "claim_task" ? text.StartsWith(expected, StringComparison.Ordinal) :
                                 tool == "set_task_active" ? text.Split('\n', 2)[0].TrimEnd('\r') == expected : text == expected)))
                            _audit.TaskLinks[(_row.Id, id)] = new AuditTaskLink(_row.Id, turn, task, Text(args, "projectId"), tool, stamp);
                    }
                    else if (type == "UserMessage")
                    {
                        // Only the exact first-line board assignment header supplies a task identity.
                        const string prefix = "MultiTerminal assignment: ";
                        var content = Object(item, "content");
                        if (content.ValueKind != JsonValueKind.Array) return;
                        foreach (var block in content.EnumerateArray())
                        {
                            string message = Text(block, "text");
                            if (message?.StartsWith(prefix, StringComparison.Ordinal) != true) continue;
                            string firstLine = message.Split('\n', 2)[0].TrimEnd('\r');
                            string[] fields = firstLine[prefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                            if (fields.Length == 2 && DateTimeOffset.TryParse(fields[1], CultureInfo.InvariantCulture,
                                    DateTimeStyles.AssumeUniversal, out _))
                                _audit.TaskLinks[(_row.Id, id)] = new AuditTaskLink(_row.Id, turn, fields[0], null, "native_assignment", stamp);
                            break;
                        }
                    }
                }

                private void ObserveTurn(JsonElement payload, DateTimeOffset stamp, bool completed)
                {
                    string turnId = Text(payload, "turn_id");
                    if (turnId == null) return;
                    var key = (_row.Id, turnId);
                    _audit.Turns.TryGetValue(key, out var turn);
                    var attribution = Object(payload, "turn_attribution");
                    string root = Text(payload, "root_turn_id") ?? Text(attribution, "root_turn_id") ?? turn?.RootTurn;
                    string parent = Text(attribution, "parent_turn_id") ?? turn?.ParentTurn;
                    string trigger = Text(attribution, "turn_trigger") ?? turn?.Trigger;
                    DateTimeOffset? start = completed ? turn?.Started : Min(stamp, turn?.Started);
                    DateTimeOffset? end = completed ? Min(stamp, turn?.Completed) : turn?.Completed;
                    long? ms = Number(payload, "duration_ms", out long duration) ? duration : turn?.DurationMs;
                    bool finalMessage = !string.IsNullOrWhiteSpace(Text(payload, "last_agent_message")) || turn?.FinalMessage == true;
                    _audit.Turns[key] = new AuditTurn(_row.Id, turnId, root, parent, trigger, start, end, ms, finalMessage);
                }

                private static DateTimeOffset Min(DateTimeOffset stamp, DateTimeOffset? prior) => prior < stamp ? prior.Value : stamp;

                private void ObserveCounter(JsonElement payload, DateTimeOffset stamp)
                {
                    var info = Object(payload, "info");
                    var total = ReadAuditTokens(Object(info, "total_token_usage"));
                    if (total == null) return;
                    var last = ReadAuditTokens(Object(info, "last_token_usage"));
                    AuditTokens delta = null;
                    string state = "first";
                    if (_total != null)
                    {
                        long input = total.Input - _total.Input, cached = total.Cached - _total.Cached;
                        long output = total.Output - _total.Output, reasoning = total.Reasoning - _total.Reasoning;
                        state = input < 0 || output < 0 ? "reset" : input == 0 && output == 0 ? "unchanged" : "changed";
                        if (state == "changed" && cached >= 0 && cached <= input && reasoning >= 0 && reasoning <= output)
                            delta = new AuditTokens(input, cached, output, reasoning);
                    }
                    long? context = Number(info, "model_context_window", out long capacity) ? capacity : null;
                    var key = (_row.Id, stamp, total, last);
                    if (!_audit.Counters.TryGetValue(key, out var prior) || (prior.State == "first" && state != "first"))
                        _audit.Counters[key] = new AuditCounter(_row.Id, _turn, stamp, _previousTime, total, last, delta, state, context);
                    _total = total;
                    _previousTime = stamp;
                }

                internal void SetReceipt(JsonElement root, JsonElement payload, int line, string response, AuditTokens usage,
                    string model, string effort, string tier)
                {
                    if (AuditTime(root, "timestamp") is not DateTimeOffset stamp || stamp > _audit._until) return;
                    var item = new AuditReceipt(_row.Id, response, Text(payload, "turn_id"), Text(payload, "root_turn_id"), stamp,
                        model, effort, tier, _cwd, usage, _path, line);
                    _audit.Receipts[response] = item;
                }

                internal void ObserveDuplicateReceipt(JsonElement root, JsonElement payload, int line, string response, AuditTokens usage)
                {
                    string tier = payload.TryGetProperty("service_tier", out _) ? Text(payload, "service_tier") : _row.Tier;
                    if (_audit.Receipts.TryGetValue(response, out var prior) && prior.Time == AuditTime(root, "timestamp") &&
                        prior.Tier == null && tier != null)
                        SetReceipt(root, payload, line, response, usage, Text(payload, "model") ?? _row.Model, _row.Effort, tier);
                }
            }
        }
    }
}
