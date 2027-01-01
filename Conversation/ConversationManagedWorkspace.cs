using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private readonly Dictionary<string, ConversationDocument> _workspaceWorkers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _closedWorkspaceViews = new(StringComparer.Ordinal);
        private Dictionary<string, ConversationSession> _workspaceHistory;
        private string _workspaceRevealPending;
        private event Action<ConversationDocument, string, JsonElement> WorkspaceOutput;
        internal string WorkspaceParentId => ManagedDelegationPolicy.WorkspaceParent(_session);
        internal bool HasPendingWorkspaceWorker => _workspaceWorkers.Values.Any(worker => !worker.IsDisposed && worker.IsPendingDelegation);

        // The worker uses the ordinary managed conversation backend with a UI-thread handle and no renderer.
        internal async Task StartWorkspaceWorkerAsync()
        {
            if (_disposing || IsDisposed) return;
            _ = Handle;
            try { await StartInitialAssignmentAsync(); }
            catch (Exception error) when (error is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException or ArgumentException)
            { Fail(error.Message); }
            finally { if (!_working && !_disposing) DisconnectAntigravity(); }
        }

        private async Task StartInitialAssignmentAsync()
        {
            if (string.IsNullOrEmpty(_initialTaskPrompt)) return;
            string prompt = _initialTaskPrompt;
            _initialTaskPrompt = null;
            await SendAsync(JsonSerializer.SerializeToElement(new
            {
                text = prompt, profileId = _session.ProfileId, provider = _session.Provider,
                model = _session.Model, effort = _session.Effort
            }));
            if (!_working) FinishManagedDelegation(false, "The assignment did not start a provider turn.");
        }

        internal void TrackWorkspaceWorker(ConversationDocument worker, bool reveal)
        {
            if (!ManagedDelegationPolicy.Same(worker.WorkspaceParentId, ConversationId) || worker.ProjectId != ProjectId)
                throw new InvalidOperationException("The worker belongs to another conversation or project.");
            if (_workspaceWorkers.TryAdd(worker.ConversationId, worker)) worker.WorkspaceOutput += RelayWorkspaceWorker;
            PublishTeam();
            if (_ready) PublishBoard();
            if (reveal) RevealWorkspaceWorker(worker.ConversationId);
        }

        internal void RevealWorkspaceWorker(string id)
        {
            if (_ready) Post("workspaceWorkerReveal", new { id });
            else _workspaceRevealPending = id;
        }

        private IEnumerable<ConversationSession> WorkspaceSessions()
        {
            if (_session.Delegation != null) return [];
            _workspaceHistory ??= _store.ListMetadata(ProjectId, int.MaxValue)
                .Where(session => ManagedDelegationPolicy.WorkspaceParent(session) == ConversationId)
                .ToDictionary(session => session.Id, StringComparer.Ordinal);
            return _workspaceHistory.Values.Where(session => !_workspaceWorkers.ContainsKey(session.Id))
                .Concat(_workspaceWorkers.Values.Where(worker => !worker.IsDisposed).Select(worker => worker._session));
        }

        private bool HasWorkspaceWorker(string id) => id != null && WorkspaceSessions().Any(session => session.Id == id);

        private string WorkspaceWorkerStatus(ConversationSession session)
        {
            if (_workspaceWorkers.TryGetValue(session.Id, out var worker) && worker._approvals.Count > 0)
                return "waiting for approval";
            if (session.Delegation.HandledUtc.HasValue) return "Ready";
            bool pending = worker != null && !worker.IsDisposed && worker.IsPendingDelegation;
            return ManagedDelegationPolicy.Describe(session, pending, _broker.GetTask(session.TaskId ?? session.LinkedTaskId)).State switch
            {
                "queued" => "pendingInit", "needs-attention" => "Needs attention", var status => status
            };
        }

        private IEnumerable<object> WorkspaceRoster() => WorkspaceSessions().Select(session =>
        {
            var profile = ManagedDelegationPolicy.IsLocalProfile(session.ProfileId)
                ? ManagedDelegationPolicy.LocalProfile(session.ProfileId) : _broker.GetProfile(session.ProfileId)?.Profile;
            return new
            {
                id = session.Id, name = profile?.DisplayName ?? session.ProfileId, role = profile?.Role,
                model = session.Delegation.Model ?? session.Model, effort = session.Delegation.Effort ?? session.Effort,
                status = WorkspaceWorkerStatus(session), runtime = session.Provider, managed = true,
                handled = session.Delegation.HandledUtc.HasValue,
                canStop = _workspaceWorkers.TryGetValue(session.Id, out var worker) && worker.IsWorking && !worker._stopRequested,
                viewClosed = _closedWorkspaceViews.Contains(session.Id)
            };
        });

        internal void RefreshManagedDelegations()
        {
            _workspaceHistory = null;
            PublishTeam();
        }

        private void RelayWorkspaceWorker(ConversationDocument worker, string type, JsonElement data)
        {
            if (_disposing || IsDisposed) return;
            string id = worker.ConversationId;
            switch (type)
            {
                case "message": PublishWorkspaceItem(id, WorkspaceMessage(data)); break;
                case "messages":
                    foreach (var entry in data.EnumerateArray()) PublishWorkspaceItem(id, WorkspaceMessage(entry));
                    break;
                case "activity": PublishWorkspaceItem(id, WorkspaceActivity(data)); break;
                case "status":
                case "workspaceWorkerState": PublishTeam(); break;
                case "approval":
                case "approvalResolved":
                case "approvalsCleared": PublishWorkspaceApprovals(worker); break;
                case "leadEvent": Post("helperEvent", new { id, method = String(data, "method"), data = data.GetProperty("data"), receivedUtc = DateTime.UtcNow }, helperId: id); break;
                case "questionAnswerFailed": Post("workspaceWorkerQuestionFailed", new { id, requestId = String(data, "id"), message = String(data, "message") }, helperId: id); break;
                case "error": PublishWorkspaceItem(id, new { id = "error", type = "error", text = String(data, "message") }); break;
            }
        }

        private void PublishWorkspaceItem(string id, object item) =>
            Post("helperEvent", new { id, method = "item/completed", data = new { item }, receivedUtc = DateTime.UtcNow }, helperId: id);

        private static object WorkspaceMessage(JsonElement entry) => new
        {
            id = String(entry, "id"), type = String(entry, "role") == "user" ? "userMessage" : "agentMessage", text = String(entry, "text")
        };

        private static object WorkspaceActivity(JsonElement entry) => new
        {
            id = String(entry, "id"), type = String(entry, "kind", "activity"), status = String(entry, "status"),
            text = String(entry, "title") + (entry.TryGetProperty("detail", out var detail) && String(detail, "output") is string output
                ? "\n" + output : "")
        };

        private bool PublishWorkspaceSnapshot(string id)
        {
            if (!HasWorkspaceWorker(id)) return false;
            var session = _workspaceWorkers.TryGetValue(id, out var worker) ? worker._session : _store.Load(id, ProjectId);
            if (session == null || session.Delegation?.ParentConversationId != ConversationId)
                throw new InvalidOperationException("The worker's saved output is unavailable.");
            var messages = session.Messages.Select(message => WorkspaceMessage(JsonSerializer.SerializeToElement(MessageData(message))));
            var activities = session.Activities.Select(WorkspaceActivity);
            var items = messages.Concat(activities);
            if (session.Delegation.State is "needs-attention" or "stopped" && session.Delegation.Result is string error)
                items = items.Append(new { id = "error", type = "error", text = error });
            Post("helper", new { id, transcript = new { turns = new[] { new { items } } } }, helperId: id);
            if (worker != null) PublishWorkspaceApprovals(worker);
            return true;
        }

        private void PublishWorkspaceApprovals(ConversationDocument worker, HelperMonitorDocument monitor = null)
        {
            var approvals = worker._approvals.Keys.Select(id =>
            {
                var request = worker._approvals[id];
                return new { id, kind = request.Method, data = request.Parameters };
            }).ToArray();
            Post("workspaceWorkerApprovals", new { id = worker.ConversationId, approvals }, monitor, worker.ConversationId);
        }

        private async Task AnswerWorkspaceWorkerApprovalAsync(JsonElement request)
        {
            string id = String(request, "workerId", "");
            string card = String(request, "id", "");
            if (!_workspaceWorkers.TryGetValue(id, out var worker) || !worker._approvals.TryGetValue(card, out var approval))
                throw new InvalidOperationException("The worker's request is no longer active.");
            if (approval.Method == UserQuestionRequest)
                await worker.AnswerQuestionAsync(request);
            else
            {
                if (String(request, "decision") is not ("accept" or "decline"))
                    throw new InvalidOperationException("Choose an approval decision.");
                await worker.AnswerApprovalAsync(request);
            }
        }

        private Task StopWorkspaceWorkerAsync(string id) => _workspaceWorkers.TryGetValue(id ?? "", out var worker) &&
            worker.IsWorking && !worker._stopRequested
            ? worker.StopAsync() : Task.CompletedTask;

        private bool CloseWorkspaceView(string id)
        {
            if (!HasWorkspaceWorker(id)) return false;
            if (_workspaceWorkers.TryGetValue(id, out var worker) && worker.IsPendingDelegation)
                throw new InvalidOperationException("This worker still has pending work. Use Hide to put its pane away.");
            _closedWorkspaceViews.Add(id);
            if (_monitors.TryGetValue(id, out var monitor) && !monitor.IsDisposed) monitor.Close();
            PublishTeam();
            Post("helperViewClosed", new { id });
            return true;
        }
    }
}
