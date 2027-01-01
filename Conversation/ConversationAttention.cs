using System;
using System.Collections.Generic;
using System.Linq;

namespace MultiTerminal.Conversation
{
    internal sealed class ConversationAttentionRow
    {
        internal string Project { get; set; }
        internal string Name { get; set; }
        internal string Status { get; set; }
        internal string Model { get; set; }
        internal string Effort { get; set; }
        internal string Assignment { get; set; }
        internal string HelperId { get; set; }
        internal int Priority { get; set; }
    }

    public sealed partial class ConversationDocument
    {
        private bool _waitingForAgent;
        private bool _leadTurnCompleted;
        internal bool HasUserAttention => _approvals.Count > 0 || _leadNativeWait != null || NeedsAttention(_status) ||
            _helpers.Values.Any(helper => NeedsAttention(String(helper, "status"))) ||
            WorkspaceSessions().Any(worker => NeedsAttention(WorkspaceWorkerStatus(worker)));

        internal IReadOnlyList<ConversationAttentionRow> GetAttentionRows()
        {
            string leadRequest = _approvals.Values.Where(approval =>
                String(approval.Parameters, "threadId") == null || String(approval.Parameters, "threadId") == _session.ThreadId)
                .Select(approval => approval.Method == "item/tool/requestUserInput" ? "Waiting for user input" : "Waiting for approval")
                .FirstOrDefault();
            string leadStatus = leadRequest ?? _leadNativeWait ?? (_waitingForAgent && _working ? "Waiting for another agent" : _status);
            if (leadRequest == null && _leadNativeWait == null && (leadStatus == "Waiting for your answer" || leadStatus == "Waiting for permission"))
                leadStatus = _working ? "Executing" : "Idle";
            if (leadStatus == "Ready") leadStatus = _leadTurnCompleted ? "Turn completed" : "Idle";
            var task = string.IsNullOrEmpty(_session.TaskId) ? null : _broker.GetTask(_session.TaskId);
            if (task != null && !string.Equals(task.ProjectId, _project.Id, StringComparison.OrdinalIgnoreCase)) task = null;
            var rows = new List<ConversationAttentionRow> { new()
            {
                Project = _project.Name, Name = _session.Title, Status = leadStatus, Model = _session.Model,
                Effort = _session.Effort, Assignment = task?.Title, Priority = NeedsAttention(leadStatus) ? 0 : 1
            } };
            foreach (var pair in _helpers)
            {
                string id = pair.Key;
                var helper = pair.Value;
                var request = _approvals.Values.FirstOrDefault(approval => String(approval.Parameters, "threadId") == id);
                string status = request.Method != null
                    ? (request.Method == "item/tool/requestUserInput" ? "Waiting for user input" : "Waiting for approval")
                    : String(helper, "status", "unknown");
                string taskId = _session.HelperTaskIds != null && _session.HelperTaskIds.TryGetValue(id, out var linked) ? linked : null;
                var assigned = taskId == null ? null : _broker.GetTask(taskId);
                if (assigned != null && !string.Equals(assigned.ProjectId, _project.Id, StringComparison.OrdinalIgnoreCase)) assigned = null;
                if (status == "completed" && assigned?.Status != "done") status = "Turn completed";
                rows.Add(new ConversationAttentionRow
                {
                    Project = _project.Name, Name = String(helper, "name", "Helper"), Status = status,
                    Model = String(helper, "model"), Effort = String(helper, "effort"),
                    Assignment = assigned?.Title ?? String(helper, "assignment"), HelperId = id,
                    Priority = NeedsAttention(status) ? 0 : 1
                });
            }
            foreach (var worker in WorkspaceSessions())
            {
                string status = WorkspaceWorkerStatus(worker);
                rows.Add(new ConversationAttentionRow
                {
                    Project = _project.Name, Name = _broker.GetProfile(worker.ProfileId)?.Profile?.DisplayName ?? worker.ProfileId,
                    Status = status, Model = worker.Delegation.Model ?? worker.Model, Effort = worker.Delegation.Effort ?? worker.Effort,
                    Assignment = worker.Title, HelperId = worker.Id, Priority = NeedsAttention(status) ? 0 : 1
                });
            }
            return rows;
        }

        private static bool NeedsAttention(string status) => new[]
        {
            "Waiting for user input", "Waiting for approval", "Needs attention", "failed", "blocked", "error", "handoff required"
        }.Contains(status, StringComparer.OrdinalIgnoreCase);

        private void ClearResolvedAttention(System.Text.Json.JsonElement parameters)
        {
            string threadId = String(parameters, "threadId");
            if (_approvals.Values.Any(item => String(item.Parameters, "threadId") == threadId)) return;
            if (threadId == null || threadId == _session.ThreadId) _leadNativeWait = null;
            else if (_helpers.TryGetValue(threadId, out var helper) &&
                new[] { "waiting for user input", "waiting for approval" }.Contains(String(helper, "status")))
                SetHelperStatus(threadId, "running");
        }
    }
}
