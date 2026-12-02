using System;
using System.Linq;
using System.Text.Json;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Conversation
{
    internal static class CompactionEligibility
    {
        internal static bool TryParseContextCommand(string text, out string nextAction)
        {
            nextAction = null;
            foreach (string command in new[] { "/compact", "/clear" })
            {
                if (!text.StartsWith(command, StringComparison.OrdinalIgnoreCase) ||
                    (text.Length > command.Length && !char.IsWhiteSpace(text[command.Length]))) continue;
                nextAction = text.Substring(command.Length).Trim();
                return true;
            }
            return false;
        }

        internal static void ObserveFollowingItem(CompactionContinuationState state, string turnId, string itemId)
        {
            if (state?.State == "observed" && state.TurnId == turnId && itemId != state.ItemId)
                state.State = "native-continued";
        }

        internal static void FinishTurn(CompactionContinuationState state, string turnId, string status, bool stopped)
        {
            if (state?.State == "observed" && state.TurnId == turnId)
                state.State = status == "completed" && !stopped ? "waiting-for-idle" : "interrupted";
        }

        // Unknown work, ownership, or revision is never enough to start another turn.
        internal static bool HasPendingWork(KanbanTask task, string project, string owner, DateTime revision, bool explicitNextAction = false)
        {
            if (task == null || task.Status != "in_progress" || task.SubStatus != "active" ||
                string.IsNullOrWhiteSpace(owner) ||
                !string.Equals(task.ProjectId, project, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(task.Assignee, owner, StringComparison.OrdinalIgnoreCase) ||
                task.UpdatedAt.ToUniversalTime() != revision.ToUniversalTime()) return false;
            try
            {
                var implementation = task.GetImplementationChecklist();
                if (implementation.Any(item => item == null)) return false;
                foreach (var item in implementation) item.NormalizeFromLegacy();
                return task.GetChecklist().Any(item => item.Status != "done") ||
                    implementation.Any(item => item.Status != "done") || explicitNextAction;
            }
            catch (JsonException) { return false; }
        }
    }
}
