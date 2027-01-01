using System;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private readonly HelperIdleTracker _helperIdle = new();
        private readonly HelperIdleTracker _helperViewIdle = new();
        private readonly Timer _helperIdleTimer = new();

        private TimeSpan HelperIdleThreshold
        {
            get
            {
                var setting = SettingsService.Default.Get("CodexHelperIdleMinutes");
                return TimeSpan.FromMinutes(int.TryParse(setting, out var minutes) && minutes >= 1 && minutes <= 1440 ? minutes : 30);
            }
        }

        private bool HelperEligibleForIdleReminder(string id)
        {
            if (!_helpers.TryGetValue(id, out var helper) || HelperViewIsClosed(helper) || String(helper, "status") != "idle") return false;
            if (_session.HelperTaskIds == null || !_session.HelperTaskIds.TryGetValue(id, out var taskId)) return true;
            var task = _broker.GetTask(taskId);
            return task != null && string.Equals(task.ProjectId, _project.Id, StringComparison.OrdinalIgnoreCase) &&
                task.Status == "in_progress" && task.SubStatus == "active";
        }

        private static bool HelperViewIsClosed(JsonElement helper) =>
            helper.ValueKind == JsonValueKind.Object && helper.TryGetProperty("viewClosed", out var closed) &&
            closed.ValueKind == JsonValueKind.True;

        private bool HelperHasPendingAttention(string id) =>
            _approvals.Values.Any(approval => String(approval.Parameters, "threadId") == id);

        internal static bool HelperCanCloseViewAutomatically(string status, string turnStatus, bool hasAssignment,
            string scopedTaskStatus, bool pendingAttention) =>
            !pendingAttention && (!hasAssignment || scopedTaskStatus == "done") &&
            (status == "completed" || (status == "idle" && turnStatus == "completed"));

        private bool HelperEligibleForViewCleanup(string id)
        {
            if (!_helpers.TryGetValue(id, out var helper) || HelperViewIsClosed(helper)) return false;
            string taskId = null;
            bool hasAssignment = _session.HelperTaskIds?.TryGetValue(id, out taskId) == true;
            var task = hasAssignment ? _broker.GetTask(taskId) : null;
            string taskStatus = task != null && string.Equals(task.ProjectId, _project.Id, StringComparison.OrdinalIgnoreCase)
                ? task.Status : null;
            return HelperCanCloseViewAutomatically(String(helper, "status"), String(helper, "turnStatus"),
                hasAssignment, taskStatus, HelperHasPendingAttention(id));
        }

        private void ReopenHelperView(string id)
        {
            if (!_helpers.TryGetValue(id, out var helper) || !HelperViewIsClosed(helper)) return;
            _helpers[id] = MergeHelperMetadata(helper, new { viewClosed = false });
            _session.Helpers[id] = _helpers[id];
            _dirty = true;
        }

        private void ObserveHelperViewStatus(string id, string status)
        {
            if (HelperHasActiveExecution(status) || status == "submitted")
            {
                ReopenHelperView(id);
                ObserveHelperActivity(id);
            }
            else if (status == "completed") ObserveHelperIdle(id);
        }

        internal void CloseHelperView(string id)
        {
            if (CloseWorkspaceView(id)) return;
            if (id == null || !_helpers.TryGetValue(id, out var helper))
                throw new InvalidOperationException("Choose a helper from this conversation.");
            string status = String(helper, "status");
            if (HelperHasActiveExecution(status) || status == "submitted" || HelperHasPendingAttention(id))
                throw new InvalidOperationException("This helper is still working or waiting for a response. Use Hide to put its pane away.");

            // Closing a view retains native identity, task links and transcript history for a related follow-up.
            _helpers[id] = MergeHelperMetadata(helper, new { viewClosed = true });
            _session.Helpers[id] = _helpers[id];
            _dirty = true;
            if (_monitors.TryGetValue(id, out var monitor) && !monitor.IsDisposed) monitor.Close();
            PublishTeam();
            Post("helperViewClosed", new { id });
            ScheduleHelperIdle();
        }

        private void ObserveHelperActivity(string id)
        {
            _helperViewIdle.ObserveActivity(id);
            if (_helperIdle.ObserveActivity(id)) Post("helperIdle", new { id, idle = false });
            ScheduleHelperIdle();
        }

        private void ObserveHelperIdle(string id)
        {
            var now = DateTime.UtcNow;
            _helperIdle.ObserveIdle(id, now);
            _helperViewIdle.ObserveIdle(id, now);
            ScheduleHelperIdle();
        }

        private void ScheduleHelperIdle()
        {
            _helperIdleTimer.Stop();
            var now = DateTime.UtcNow;
            var threshold = HelperIdleThreshold;
            var delay = _helperIdle.NextDelay(now, threshold, HelperEligibleForIdleReminder);
            var cleanup = _helperViewIdle.NextDelay(now, threshold, HelperEligibleForViewCleanup);
            if (cleanup.HasValue && (!delay.HasValue || cleanup.Value < delay.Value)) delay = cleanup;
            if (!delay.HasValue || _disposing) return;
            _helperIdleTimer.Interval = (int)Math.Clamp(Math.Ceiling(delay.Value.TotalMilliseconds), 1, int.MaxValue);
            _helperIdleTimer.Start();
        }

        private void OnHelperIdleTimer(object sender, EventArgs args)
        {
            _helperIdleTimer.Stop();
            var now = DateTime.UtcNow;
            var threshold = HelperIdleThreshold;
            foreach (var id in _helperViewIdle.TakeDue(now, threshold, HelperEligibleForViewCleanup)) CloseHelperView(id);
            foreach (var id in _helperIdle.TakeDue(now, threshold, HelperEligibleForIdleReminder))
                Post("helperIdle", new { id, idle = true, minutes = (int)threshold.TotalMinutes });
            ScheduleHelperIdle();
        }

        private void HandleNativeHelperStatus(string id, JsonElement nativeStatus)
        {
            string type = String(nativeStatus, "type");
            if (type == "idle")
            {
                SetHelperStatus(id, "idle");
                ObserveHelperIdle(id);
            }
            else
            {
                ObserveHelperActivity(id);
                if (type == "active")
                {
                    var flags = nativeStatus.TryGetProperty("activeFlags", out var value) && value.ValueKind == JsonValueKind.Array
                        ? value.EnumerateArray().Where(flag => flag.ValueKind == JsonValueKind.String).Select(flag => flag.GetString()).ToArray()
                        : Array.Empty<string>();
                    string status = flags.Contains("waitingOnUserInput") ? "waiting for user input"
                        : flags.Contains("waitingOnApproval") ? "waiting for approval" : "running";
                    SetHelperStatus(id, status);
                }
                else if (type == "notLoaded") SetHelperStatus(id, "not loaded");
                else if (type == "systemError") SetHelperStatus(id, "error");
            }
            PublishTeam();
        }
    }
}
