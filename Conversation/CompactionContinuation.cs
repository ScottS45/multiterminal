using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private string _ownedTurnId;
        private string _leadNativeStatus;
        private bool _automaticContinuationUsed;
        private bool _userRequestedCompaction;
        private string _requestedNextAction;

        private void ObserveCompactionItem(string method, JsonElement data, JsonElement item)
        {
            string itemId = String(item, "id");
            string turnId = String(data, "turnId");
            var candidate = _session.CompactionContinuation;
            string previousState = candidate?.State;
            CompactionEligibility.ObserveFollowingItem(candidate, turnId, itemId);
            if (candidate?.State != previousState) _dirty = true;
            if (method != "item/completed" || String(item, "type") != "contextCompaction" ||
                itemId == null || turnId != _ownedTurnId || _automaticContinuationUsed ||
                (_userRequestedCompaction && string.IsNullOrWhiteSpace(_requestedNextAction)) || _stopRequested || _session.TaskId == null ||
                candidate?.ItemId == itemId) return;
            var task = _broker.GetTask(_session.TaskId);
            if (task == null || !CompactionEligibility.HasPendingWork(task, _project.Id, _identity, task.UpdatedAt,
                !string.IsNullOrWhiteSpace(_requestedNextAction))) return;
            _session.CompactionContinuation = new CompactionContinuationState
            {
                ThreadId = _session.ThreadId, TurnId = turnId, ItemId = itemId,
                TaskId = task.Id, TaskRevision = task.UpdatedAt, State = "observed", NextAction = _requestedNextAction
            };
            _dirty = true;
            SaveIfDirty();
            if (_session.AutoCheckpoint) _ = SaveLocalCheckpointAsync();
        }

        private void ObserveCompactionTurnEnd(JsonElement data, string status)
        {
            var candidate = _session.CompactionContinuation;
            if (candidate == null || candidate.State != "observed" ||
                !data.TryGetProperty("turn", out var turn) || String(turn, "id") != candidate.TurnId) return;
            CompactionEligibility.FinishTurn(candidate, String(turn, "id"), status, _stopRequested);
            _dirty = true;
            SaveIfDirty();
            if (candidate.State == "waiting-for-idle") SetStatus("Waiting for native thread after compaction");
            if (_leadNativeStatus == "idle") _ = ContinueAfterCompactionAsync();
        }

        private async Task ContinueAfterCompactionAsync()
        {
            var candidate = _session.CompactionContinuation;
            if (candidate == null || candidate.State != "waiting-for-idle" || _leadNativeStatus != "idle" ||
                _stopRequested || _working || _automaticContinuationUsed || _approvals.Count != 0 ||
                _ownership == null || !_threadReady || _codex == null ||
                candidate.ThreadId != _session.ThreadId || candidate.TurnId != _ownedTurnId ||
                candidate.TaskId != _session.TaskId) return;
            var task = _broker.GetTask(candidate.TaskId);
            if (!CompactionEligibility.HasPendingWork(task, _project.Id, _identity, candidate.TaskRevision,
                !string.IsNullOrWhiteSpace(candidate.NextAction)))
            {
                candidate.State = "task-changed";
                _dirty = true;
                SaveIfDirty();
                SetStatus("Task changed; continuation skipped");
                return;
            }

            // Persist the one-shot decision before sending. An interrupted request
            // is reported as uncertain instead of being replayed on reconnect.
            candidate.State = "submitted";
            try { _store.Save(_session); }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                candidate.State = "save-failed";
                Post("error", new { message = "Could not save compaction continuation: " + error.Message });
                return;
            }
            // A task can be reassigned while its continuation receipt is saved.
            if (!CompactionEligibility.HasPendingWork(_broker.GetTask(candidate.TaskId), _project.Id, _identity, candidate.TaskRevision,
                !string.IsNullOrWhiteSpace(candidate.NextAction)))
            {
                candidate.State = "task-changed";
                _dirty = true;
                SaveIfDirty();
                SetStatus("Task changed; continuation skipped");
                return;
            }
            _automaticContinuationUsed = true;
            _working = true;
            _leadNativeStatus = null;
            string text = "Continue the existing assigned task " + candidate.TaskId +
                ". Use its current board and checkpoint, finish remaining authorized work, and verify it.";
            if (!string.IsNullOrWhiteSpace(candidate.NextAction)) text += " Next action: " + candidate.NextAction;
            var message = new ConversationMessage { Role = "user", Text = text };
            _session.Messages.Add(message);
            _dirty = true;
            SaveIfDirty();
            Post("message", MessageData(message));
            SetStatus("Continuing after compaction");
            try
            {
                var result = await _codex.SendAsync(_session, text, Array.Empty<ConversationAttachment>());
                _turnId = result.GetProperty("turn").GetProperty("id").GetString();
                candidate.State = "accepted";
                _dirty = true;
                SaveIfDirty();
                if (_stopRequested) await StopAsync();
            }
            catch (Exception error)
            {
                candidate.State = "delivery-unknown";
                _dirty = true;
                SaveIfDirty();
                _working = false;
                _turnId = null;
                Post("error", new { message = "Compaction continuation could not be confirmed. Inspect the original thread before retrying: " + error.Message });
                SetStatus(HelpersActive ? "Helpers running; continuation needs attention" : "Continuation needs attention");
            }
        }
    }
}
