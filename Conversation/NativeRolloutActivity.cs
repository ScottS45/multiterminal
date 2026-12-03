using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MultiTerminal.Conversation
{
    // Collect activity from the usage reader's existing scan. Content stays in the rollout.
    internal sealed class NativeRolloutActivity
    {
        internal sealed record Outlier(string Tool, int Bytes, string Path, int Line);
        private sealed record Call(string Tool, string Fingerprint);
        private readonly Dictionary<string, Call> _pending = new(StringComparer.Ordinal);
        private readonly HashSet<string> _callIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _outputIds = new(StringComparer.Ordinal);
        private readonly HashSet<(string, string)> _previousResults = new();
        private readonly HashSet<string> _operations = new(StringComparer.Ordinal);
        private readonly HashSet<string> _nativeCommands = new(StringComparer.Ordinal);
        private readonly HashSet<string> _compactions = new(StringComparer.Ordinal);
        private readonly HashSet<string> _approvalRequests = new(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _completedTurns = new(StringComparer.Ordinal);
        private readonly HashSet<string> _interruptedTurns = new(StringComparer.Ordinal);
        private readonly List<Outlier> _largest = new();

        public int ToolCalls { get; private set; }
        public int ToolReturns { get; private set; }
        public long ReturnedBytes { get; private set; }
        public int RepeatedCalls { get; private set; }
        public int UnchangedWaits { get; private set; }
        public int ProgressWaits { get; private set; }
        public int CompletedWaits { get; private set; }
        public int OtherWaits { get; private set; }
        public int NativeCommands { get; private set; }
        public int Compactions { get; private set; }
        public int ApprovalMarkers { get; private set; }
        public int CompletedTurns { get; private set; }
        public int InterruptedTurns { get; private set; }
        public long CompletedTurnMs { get; private set; }
        public IReadOnlyList<Outlier> Largest => _largest;

        private static string Fingerprint(string value) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

        internal void Observe(string type, JsonElement payload, string thread, bool isRoot, string path, int line)
        {
            string kind = NativeUsageReader.Text(payload, "type");
            string owner = NativeUsageReader.Text(payload, "thread_id");
            // Forked transcripts can copy ownerless response items. Only count these for the selected root.
            bool owned = string.Equals(owner, thread, StringComparison.OrdinalIgnoreCase);
            if (owner != null && !owned) return;
            if (type == "event_msg")
            {
                var item = NativeUsageReader.Object(payload, "item");
                string id = NativeUsageReader.Text(item, "id");
                if (kind == "item_completed" && owned && id != null)
                {
                    switch (NativeUsageReader.Text(item, "type"))
                    {
                        case "CommandExecution": _nativeCommands.Add(id); break;
                        case "ContextCompaction": _compactions.Add(id); break;
                    }
                }
                string turnId = NativeUsageReader.Text(payload, "turn_id");
                if ((owned || isRoot) && turnId != null)
                {
                    if (kind == "task_complete" && NativeUsageReader.Number(payload, "duration_ms", out long ms))
                        _completedTurns[turnId] = ms;
                    if (kind == "turn_aborted") _interruptedTurns.Add(turnId);
                }
                if ((owned || isRoot) && kind is "exec_approval_request" or "apply_patch_approval_request" or "approval_request")
                {
                    string key = NativeUsageReader.Text(payload, "approval_id") ?? NativeUsageReader.Text(payload, "call_id");
                    _approvalRequests.Add(key ?? $"{path}:{line}");
                }
                return;
            }
            if (type != "response_item" || (!owned && !isRoot)) return;
            string callId = NativeUsageReader.Text(payload, "call_id");
            if (callId == null) return;
            if (kind is "function_call" or "custom_tool_call" or "mcp_tool_call")
            {
                string name = NativeUsageReader.Text(payload, "name") ?? "Unknown tool";
                var args = NativeUsageReader.Object(payload, kind == "custom_tool_call" ? "input" : "arguments");
                if (!_callIds.Add(callId)) return;
                string fingerprint = Fingerprint(name + "\n" + (args.ValueKind == JsonValueKind.Undefined ? "" : args.GetRawText()));
                if (!_operations.Add(fingerprint)) RepeatedCalls++;
                _pending.Add(callId, new Call(name, fingerprint));
            }
            else if (kind is "function_call_output" or "custom_tool_call_output" or "mcp_tool_call_output")
            {
                if (!_pending.Remove(callId, out var call) || !_outputIds.Add(callId)) return;
                var value = NativeUsageReader.Object(payload, "output");
                if (value.ValueKind == JsonValueKind.Undefined) value = NativeUsageReader.Object(payload, "result");
                if (value.ValueKind == JsonValueKind.Undefined) return;
                string output = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
                int bytes = Encoding.UTF8.GetByteCount(output);
                ReturnedBytes += bytes;
                ToolReturns++;
                if (_largest.Count < 3 || bytes > _largest[^1].Bytes)
                {
                    _largest.Add(new Outlier(call.Tool, bytes, path, line));
                    _largest.Sort((a, b) => b.Bytes.CompareTo(a.Bytes));
                    if (_largest.Count > 3) _largest.RemoveAt(3);
                }
                if (call.Tool is "wait" or "functions.wait")
                {
                    if (output.Contains("Script completed", StringComparison.OrdinalIgnoreCase)) CompletedWaits++;
                    else if (!_previousResults.Add((call.Fingerprint, Fingerprint(output)))) UnchangedWaits++;
                    else if (output.Contains("Script running with cell ID", StringComparison.OrdinalIgnoreCase)) ProgressWaits++;
                    else OtherWaits++;
                }
            }
        }

        internal void ReleaseScanState()
        {
            ToolCalls = _callIds.Count;
            NativeCommands = _nativeCommands.Count;
            Compactions = _compactions.Count;
            ApprovalMarkers = _approvalRequests.Count;
            CompletedTurns = _completedTurns.Count;
            InterruptedTurns = _interruptedTurns.Count;
            CompletedTurnMs = _completedTurns.Values.Sum();
            _pending.Clear(); _pending.TrimExcess();
            _callIds.Clear(); _callIds.TrimExcess();
            _outputIds.Clear(); _outputIds.TrimExcess();
            _operations.Clear(); _operations.TrimExcess();
            _previousResults.Clear(); _previousResults.TrimExcess();
            _nativeCommands.Clear(); _nativeCommands.TrimExcess();
            _compactions.Clear(); _compactions.TrimExcess();
            _approvalRequests.Clear(); _approvalRequests.TrimExcess();
            _completedTurns.Clear(); _completedTurns.TrimExcess();
            _interruptedTurns.Clear(); _interruptedTurns.TrimExcess();
        }
    }
}
