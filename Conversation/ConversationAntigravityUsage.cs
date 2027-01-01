using System;
using System.Linq;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed record AntigravityPoolObservation(string Group, string Window, double PercentagePoints);
    public sealed record AntigravityTaskObservation(string TaskId, string Model, string Effort, string StopReason,
        double ElapsedSeconds, bool BoardCompleted, DateTimeOffset ObservedAt, AntigravityPoolObservation[] PoolChanges)
    {
        public string ProjectId { get; init; }
        public string ConversationId { get; init; }
        public string ProviderSessionId { get; init; }
        public string Provider { get; init; }
        public string BillableUsageStatus { get; init; }
    }

    public sealed partial class ConversationDocument
    {
        private AntigravityQuota.Snapshot _antigravityQuota;
        private AntigravityQuota.Snapshot _antigravityTaskBaseline;

        private async Task RefreshAntigravityUsageAsync()
        {
            Post("antigravityQuota", new { loading = true, snapshot = _antigravityQuota });
            try
            {
                _antigravityQuota = await AntigravityQuota.ReadAsync(fresh: true);
                Post("antigravityQuota", new { loading = false, snapshot = _antigravityQuota });
            }
            catch (Exception)
            {
                Post("antigravityQuota", new { loading = false, error = true, snapshot = _antigravityQuota });
            }
        }

        private async Task CaptureAntigravityTaskBaselineAsync()
        {
            _antigravityTaskBaseline = null;
            if (string.IsNullOrWhiteSpace(_session.TaskId)) return;
            try { _antigravityTaskBaseline = await AntigravityQuota.ReadAsync(fresh: true); }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or System.Text.Json.JsonException or
                System.ComponentModel.Win32Exception or OperationCanceledException)
            {
                // Task execution and its outcome do not depend on optional quota telemetry.
            }
        }

        private async Task ObserveAntigravityTaskAsync(string taskId, string model, string effort, TimeSpan elapsed,
            string stopReason, AntigravityQuota.Snapshot before)
        {
            if (string.IsNullOrWhiteSpace(taskId)) return;
            var card = _broker.GetTask(taskId);
            if (card == null || !ManagedDelegationPolicy.Same(card.ProjectId, ProjectId)) return;
            bool done = card.Status == "done" && ManagedDelegationPolicy.Same(card.Assignee, _identity);
            var conversation = _session;
            var providerSession = conversation.ThreadId;
            var project = ProjectId;
            AntigravityQuota.Snapshot after = null;
            try { if (before != null) after = await AntigravityQuota.ReadAsync(fresh: true); }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or System.Text.Json.JsonException or
                System.ComponentModel.Win32Exception or OperationCanceledException) { }
            if (_disposing || !ReferenceEquals(_session, conversation)) return;
            var changes = before == null || after == null ? [] :
                (from newerGroup in after.Groups
                 from newer in newerGroup.Buckets
                 from olderGroup in before.Groups
                 where newerGroup.Name == olderGroup.Name
                 from older in olderGroup.Buckets
                 where newer.Id == older.Id
                 where newer.ResetTime.HasValue && newer.ResetTime == older.ResetTime && newer.RemainingFraction <= older.RemainingFraction
                 select new AntigravityPoolObservation(newerGroup.Name, newer.Window,
                     (older.RemainingFraction - newer.RemainingFraction) * 100)).ToArray();
            // Quota-pool deltas are account observations, not billable usage for this assignment.
            conversation.AntigravityTaskUsage.Add(new(taskId, model, effort, stopReason, elapsed.TotalSeconds, done,
                DateTimeOffset.UtcNow, changes)
            {
                ProjectId = project,
                ConversationId = conversation.Id,
                ProviderSessionId = providerSession,
                Provider = conversation.Provider,
                BillableUsageStatus = "unavailable"
            });
            _dirty = true;
            SaveIfDirty();
            Post("antigravityTaskUsage", _session.AntigravityTaskUsage);
        }
    }
}
