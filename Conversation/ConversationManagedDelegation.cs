using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private int _delegatedMessageStart;
        private string _delegatedTurnId;
        private string _managedDelegationStopReason;
        private readonly Queue<ManagedDelegationNotice> _managedLeadNotices = new();
        private bool _deliveringManagedLeadNotice;

        internal event Action<ManagedDelegationNotice> ManagedDelegationEnded;

        internal string ManagedProvider => _session.Provider;
        internal string ManagedTaskId => _session.TaskId ?? (_session.Delegation != null ? _session.LinkedTaskId : null);
        internal string ManagedIdentity => _identity;
        internal bool IsPendingDelegation => _working || _initialTaskPrompt != null;
        internal bool CanDelegateManagedTask => _session.Delegation == null &&
            (_session.Provider == "codex" || (_session.Provider == AntigravityProvider &&
             _session.ProfileId != null && _broker.GetProfile(_session.ProfileId)?.Profile?.IsTeamLead == true));

        internal bool AuthenticatesDelegation(string conversationId, string nonce) => !_disposing && _identity != null &&
            string.Equals(_session.Id, conversationId, StringComparison.Ordinal) && nonce?.Length == _nonce.Length &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(nonce), Encoding.ASCII.GetBytes(_nonce));

        internal void ReserveManagedDelegation()
        {
            // Persist the dispatch while the ordinary conversation/task locks are held, before any model turn starts.
            EnsureOwnership();
            _store.Save(_session, indexHistory: false);
        }

        private void BeginManagedDelegation()
        {
            var dispatch = _session.Delegation;
            if (dispatch?.State != "queued") return;
            _delegatedMessageStart = _session.Messages.Count;
            dispatch.State = "running";
            _pendingExtraction = null;
            dispatch.StartedUtc = DateTime.UtcNow;
            dispatch.Model = _session.Model;
            dispatch.Effort = _session.Effort;
            Post("workspaceWorkerState", new { });
        }

        private void FinishManagedDelegation(bool finishedTurn, string failure = null)
        {
            var dispatch = _session.Delegation;
            if (dispatch?.State is not ("queued" or "running")) return;
            var task = _broker.GetTask(ManagedTaskId);
            bool boardCompleted = finishedTurn && task?.Status == "done" &&
                ManagedDelegationPolicy.Same(task.ProjectId, ProjectId) && ManagedDelegationPolicy.Same(task.Assignee, _identity);
            dispatch.FinishedUtc = DateTime.UtcNow;
            dispatch.TurnId = _delegatedTurnId;
            dispatch.BoardCompleted = boardCompleted;
            dispatch.State = _stopRequested ? "stopped" : boardCompleted ? "completed" : finishedTurn ? "review-needed" : "needs-attention";
            string result = finishedTurn ? string.Join("\n\n", _session.Messages.Skip(_delegatedMessageStart)
                .Where(message => message.Role == "assistant").Select(message => message.Text)) : failure;
            dispatch.Result = result?.Length > 6000 ? result[..6000] + "\n[Full response in the conversation]" : result;
            // Commit the raw answer with the same durable completion as its display text.
            dispatch.Extraction = finishedTurn && !_stopRequested ? _pendingExtraction : null;
            _pendingExtraction = null;
            _dirty = true;
            SaveIfDirty();
            Post("workspaceWorkerState", new { });
            if (_dirty) return;
            if (_registeredTerminalId != null) _ = NotifyDelegatingLeadAsync(dispatch);
            if (ManagedDelegationNotice.FromSaved(_session) is { } notice)
                ManagedDelegationEnded?.Invoke(notice);
            if (boardCompleted && _session.Provider == AntigravityProvider && !string.IsNullOrWhiteSpace(dispatch.TurnId))
                _ = RetainVerifiedAntigravityTaskAsync(ManagedTaskId, _identity, _session.ThreadId, dispatch.TurnId, task.UpdatedAt);
        }

        private async Task RetainVerifiedAntigravityTaskAsync(string taskId, string assignee, string thread, string turn, DateTime revision)
        {
            string state = await AntigravityCompletionEvidence.RecordAsync(MemoryProjectWorkspace(), _session.WorkingDirectory,
                ProjectId, taskId, assignee, thread, turn, revision);
            if (!_disposing) _antigravityLearningState = state;
        }

        private async Task NotifyDelegatingLeadAsync(ManagedDelegation dispatch)
        {
            string summary = $"Assignment {ManagedTaskId}: {dispatch.State} ({_session.Provider}, {dispatch.Model ?? "model unavailable"}). " +
                $"Read the result with get_delegation and conversation ID {_session.Id}.";
            try { await _broker.SendMessage(_registeredTerminalId, dispatch.ParentIdentity, summary, "high"); }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException)
            {
                // The persisted result remains readable if the parent is closed or its inbox cannot be reached.
                System.Diagnostics.Trace.TraceWarning("Delegation notification could not be sent: {0}", error.GetType().Name);
            }
        }

        internal void ReceiveManagedDelegationNotice(ManagedDelegationNotice notice)
        {
            if (_disposing || IsDisposed || notice.ParentConversationId != ConversationId) return;
            _managedLeadNotices.Enqueue(notice);
            ScheduleManagedLeadWake();
        }

        internal void AcknowledgeManagedDelegation()
        {
            bool pending = IsPendingDelegation;
            if (!ManagedDelegationPolicy.CanAcknowledge(_session, pending))
                throw new InvalidOperationException("The helper has not reached a terminal outcome.");
            if (_session.Delegation.HandledUtc.HasValue) return;
            bool acquired = _ownership == null;
            EnsureOwnership(includeTask: false);
            try { SaveManagedAcknowledgement(_store, _session, open: pending); }
            finally { if (acquired) ReleaseOwnership(); }
        }

        internal static void SaveManagedAcknowledgement(ConversationStore store, ConversationSession session, bool open = true)
        {
            var dispatch = session.Delegation;
            if (dispatch.HandledUtc.HasValue) return;
            if (!ManagedDelegationPolicy.CanAcknowledge(session, open))
                throw new InvalidOperationException("The helper has not reached a terminal outcome.");

            string priorState = dispatch.State;
            var priorFinished = dispatch.FinishedUtc;
            var acknowledged = DateTime.UtcNow;
            // Persist recovery of an abandoned turn so reopening its pane cannot change it back to running.
            if (!open && dispatch.State is "queued" or "running")
            {
                dispatch.State = "interrupted";
                dispatch.FinishedUtc ??= acknowledged;
            }
            dispatch.HandledUtc = acknowledged;
            try { store.Save(session, indexHistory: false); }
            catch
            {
                dispatch.State = priorState;
                dispatch.FinishedUtc = priorFinished;
                dispatch.HandledUtc = null;
                throw;
            }
        }

        private void ScheduleManagedLeadWake()
        {
            if (_deliveringManagedLeadNotice || _managedLeadNotices.Count == 0 ||
                _disposing || IsDisposed || !IsHandleCreated || _stopRequested ||
                _goalCommandRunning || _nativeCommandPanelOpen || _steering || _approvals.Count != 0 ||
                (_working && !CanSteerLead)) return;

            // Run outside the worker's completion and the lead's current event handler.
            _deliveringManagedLeadNotice = true;
            BeginInvoke(new Action(() => _ = DeliverManagedLeadNoticeAsync()));
        }

        private async Task DeliverManagedLeadNoticeAsync()
        {
            string interruptedTurn = _turnId;
            bool delivered = false;
            try
            {
                if (_disposing || IsDisposed || _stopRequested || _goalCommandRunning ||
                    _nativeCommandPanelOpen || _steering || _approvals.Count != 0 ||
                    (_working && !CanSteerLead)) return;
                string text = _managedLeadNotices.Peek().LeadInstruction;
                // Reuse active steering or the idle send path, preserving the lead's provider and ownership.
                delivered = _working
                    ? await SteerLeadAsync(JsonSerializer.SerializeToElement(new { text }))
                    : !string.IsNullOrWhiteSpace(await SendAsync(JsonSerializer.SerializeToElement(new
                    {
                        text, profileId = _session.ProfileId, provider = _session.Provider,
                        model = _session.Model, effort = _session.Effort
                    })));
                if (delivered) _managedLeadNotices.Dequeue();
            }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Managed lead wake could not be sent: {0}", error.GetType().Name);
            }
            finally
            {
                _deliveringManagedLeadNotice = false;
                // A failed steer remains queued. Retry only when the lead advanced to a different turn.
                if (delivered || (interruptedTurn != null && interruptedTurn != _turnId)) ScheduleManagedLeadWake();
            }
        }
    }
}
