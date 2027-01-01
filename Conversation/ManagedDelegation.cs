using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Text.Json;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Conversation
{
    /// <summary>Durable Task Board dispatch and the result observed by its managed conversation.</summary>
    public sealed class ManagedDelegation
    {
        public string ParentConversationId { get; set; }
        public string ParentIdentity { get; set; }
        public string ParentTaskId { get; set; }
        public bool AgentWorkspace { get; set; }
        public string State { get; set; } = "queued";
        public string Result { get; set; }
        public LocalExtractionResult Extraction { get; set; }
        public DateTime QueuedUtc { get; set; } = DateTime.UtcNow;
        public DateTime? StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
        public DateTime? HandledUtc { get; set; }
        public string Model { get; set; }
        public string Effort { get; set; }
        public string TurnId { get; set; }
        public bool BoardCompleted { get; set; }
        public string WorkloadClass { get; set; }
    }

    public sealed record ManagedDelegationRequest(string ParentConversationId, string TaskId, string ProfileId,
        string WorkloadClass = null);

    public sealed record ManagedDelegationResult(int Status, string State, string ConversationId = null,
        string TaskId = null, string Provider = null, string ProfileId = null, string Model = null, string Effort = null,
        bool BoardCompleted = false, double? ElapsedSeconds = null, string Result = null, string Error = null,
        string TaskStatus = null, DateTime? HandledUtc = null, LocalExtractionResult Extraction = null,
        string ProjectId = null, string ProviderSessionId = null, string BillableUsageStatus = null);

    internal sealed record ManagedDelegationNotice(string ParentConversationId, string ConversationId, string State)
    {
        internal static ManagedDelegationNotice FromSaved(ConversationSession session) =>
            session.Delegation is { FinishedUtc: not null } dispatch &&
            dispatch.State is "completed" or "review-needed" or "stopped" or "needs-attention"
                ? new(dispatch.ParentConversationId, session.Id, dispatch.State)
                : null;

        internal string LeadInstruction =>
            $"[MultiTerminal managed handoff] Helper conversation {ConversationId} ended with state {State}. " +
            "Read its saved outcome once using get_delegation with this conversation ID. " +
            "After reviewing the result or stop reason, call get_delegation with handled: true to make the helper Ready, " +
            "then present the result for review or explain what stopped and what remains. " +
            "Do not wait for the user to ask, poll the card, or automatically redispatch the helper.";
    }

    internal static class ManagedDelegationPolicy
    {
        // The built-in local profiles run only in advisory conversations.
        internal const string LocalReviewerId = "local-qwen4";
        internal const string LocalReasoningId = "local-qwen27";
        internal const string AutoLocalId = "auto-local";
        internal const string AutoReasoningId = "auto-qwen27";
        internal const string Q4TandemId = "q4-tandem-think";
        internal const string Q38TandemId = "q38-tandem-iq3";

        internal static bool AutomaticLocal(string id) => Same(id, AutoLocalId) || Same(id, AutoReasoningId);

        internal static TeamMemberProfile[] LocalProfiles() =>
            [LocalProfile(AutoLocalId), LocalReviewer(), LocalProfile(LocalReasoningId), LocalProfile(Q4TandemId), LocalProfile(Q38TandemId)];

        internal static TeamMemberProfile LocalReviewer() =>
            BuiltIn(LocalReviewerId, "Qwen4", "Local advisory reviewer (read-only)", "q4");

        internal static bool IsLocalProfile(string id) => AutomaticLocal(id) || Same(id, LocalReviewerId) ||
            Same(id, LocalReasoningId) || Same(id, Q4TandemId) || Same(id, Q38TandemId);

        internal static TeamMemberProfile LocalProfile(string id) => id?.ToLowerInvariant() switch
        {
            AutoLocalId or AutoReasoningId => BuiltIn(AutoLocalId, "Automatic local helper", "Local advisory routing (read-only)", "auto"),
            LocalReviewerId => LocalReviewer(),
            LocalReasoningId => BuiltIn(LocalReasoningId, "Qwen 27B", "Local reasoning advisor (read-only)", "reasoning"),
            Q4TandemId => BuiltIn(Q4TandemId, "Qwen4 Tandem", "Local optimized reasoning (read-only)", Q4TandemId),
            Q38TandemId => BuiltIn(Q38TandemId, "Qwen 27B Tandem", "Local optimized advisory (read-only)", Q38TandemId),
            _ => null
        };

        private static TeamMemberProfile BuiltIn(string id, string displayName, string role, string model) => new()
        {
            Id = id, DisplayName = displayName, RuntimeProvider = "local", Role = role,
            PreferredModel = model, PreferredReasoningEffort = "low"
        };

        internal static bool ValidWorkloadClass(string value) => value is null or "routine" or "reasoning" or "mechanical";

        // Keep older automatic dispatches addressable without changing the profile of a saved worker.
        internal static bool MatchesPreviousProfile(string requested, string previous) =>
            Same(LocalProfile(requested)?.Id ?? requested, previous) ||
            (Same(requested, AutoReasoningId) && Same(previous, LocalReasoningId)) ||
            (Same(requested, AutoLocalId) && Same(previous, LocalReviewerId));

        // Only advertise the local reviewer where the bridge can bind an exact project scope.
        internal static bool LocalAvailable(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory)) return false;
            try
            {
                string registry = Path.Combine(MultiTerminal.Services.CodexEdition.CompanionToolsRoot, "integrations", "task-checkpoints", "registry.json");
                using var doc = JsonDocument.Parse(File.ReadAllText(registry));
                string path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
                return doc.RootElement.TryGetProperty("roots", out var roots) &&
                    roots.ValueKind == JsonValueKind.Object &&
                    roots.EnumerateObject().Any(root => Same(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Name)), path));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                return false;
            }
        }

        // Routing is opt-in. A local advisory turn cannot take a write assignment
        // or forward an unmatched card to another provider.
        internal static string AdvisoryMode(string title)
        {
            string verb = (title ?? "").Trim().Split(new[] { ' ', ':', '-' }, 2)[0].ToLowerInvariant();
            return verb switch
            {
                "review" or "audit" => "/review",
                "validate" or "verify" or "check" => "/validate",
                "summarize" or "summarise" or "analyze" or "analyse" => "/fast",
                "extract" or "classify" => "/extract",
                "propose" or "draft" => "/propose",
                "compare" or "architect" => "/architect",
                _ => null
            };
        }

        internal static bool IsCrossProvider(string lead, string target) =>
            (lead == "codex" && target is "antigravity" or "local") ||
            (lead == "antigravity" && target is "codex" or "local");

        // Same-provider dispatch is limited to explicitly configured Codex helper models.
        internal static bool AllowsManagedRoute(string lead, string target, TeamMemberProfile profile) =>
            IsCrossProvider(lead, target) ||
            (lead == "codex" && target == "codex" &&
             profile?.PreferredModel is "gpt-6-luna" or "gpt-6.1-terra");
        // Older delegated Qwen reviews were saved before they used the lead's helper workspace.
        internal static string WorkspaceParent(ConversationSession session) =>
            session.Delegation?.AgentWorkspace == true || session.Provider == "local"
                ? session.Delegation?.ParentConversationId : null;

        internal static bool ProfileAvailableInProject(TeamMemberProfile profile, string projectId)
        {
            var projects = profile.GetProjectIds();
            return projects.Count == 0 || projects.Any(id => Same(id, projectId));
        }

        internal static string ValidateTask(KanbanTask task, string projectId, string parentTaskId, string profileId)
        {
            if (task == null || !Same(task.ProjectId, projectId)) return "Choose a task in this conversation's project.";
            if (Same(task.Id, parentTaskId)) return "Keep the lead's assignment and delegate a separate Task Board card.";
            if (task.Status != "todo" || task.PausedAt.HasValue) return "Choose an available To Do task. Active, paused and completed assignments retain their owners.";
            if (!string.IsNullOrWhiteSpace(task.Assignee) && !Same(task.Assignee, profileId))
                return "This task belongs to another assignee. Choose its assigned profile or a different task.";
            if (task.IsQuickTask) return "Quick tasks are attribution records. Delegate an ordinary Task Board card.";
            return null;
        }

        internal static bool Same(string left, string right) =>
            !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

        internal static ManagedDelegationResult Describe(ConversationSession session, bool open, KanbanTask task = null)
        {
            var item = session.Delegation;
            string taskStatus = task != null && Same(task.Id, session.TaskId ?? session.LinkedTaskId) && Same(task.ProjectId, session.ProjectId) ? task.Status : null;
            string state = !open && item.State is "queued" or "running" ? "interrupted" : item.State;
            // A lead can accept a successful result after the worker has saved its completion snapshot.
            bool acceptedAfterTurn = state == "review-needed" && taskStatus == "done";
            if (acceptedAfterTurn) state = "completed";
            double? seconds = item.FinishedUtc.HasValue && item.StartedUtc.HasValue
                ? Math.Max(0, (item.FinishedUtc.Value - item.StartedUtc.Value).TotalSeconds) : null;
            return new(200, state, session.Id, session.TaskId ?? session.LinkedTaskId, session.Provider, session.ProfileId,
                item.Model, item.Effort, item.BoardCompleted || acceptedAfterTurn, seconds, item.Result,
                TaskStatus: taskStatus, HandledUtc: item.HandledUtc, Extraction: item.Extraction,
                ProjectId: session.ProjectId, ProviderSessionId: session.ThreadId,
                BillableUsageStatus: Same(session.Provider, "antigravity") ? "unavailable" : null);
        }

        internal static bool CanAcknowledge(ConversationSession session, bool open) =>
            Describe(session, open).State is "completed" or "review-needed" or "stopped" or "needs-attention" or "interrupted";

        internal static ConversationSession FindRetry(IEnumerable<ConversationSession> sessions, string parent, string taskId) =>
            sessions.FirstOrDefault(item => Same(item.Delegation?.ParentConversationId, parent) && Same(item.TaskId ?? item.LinkedTaskId, taskId));
    }
}
