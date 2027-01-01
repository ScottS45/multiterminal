using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MultiTerminal.Conversation;
using MultiTerminal.Models;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal
{
    public partial class MainForm
    {
        private readonly Dictionary<string, ConversationDocument> _managedWorkspaceWorkers = new(StringComparer.Ordinal);
        private static readonly ManagedDelegationResult UnavailableDelegation = new(503, "unavailable",
            Error: "MultiTerminal's window is not ready. Check the original Task Board card before retrying.");

        private ConversationDocument FindDelegationLead(string projectId, string id, string nonce) =>
            OpenProjectPanes(projectId).FirstOrDefault(pane => pane.AuthenticatesDelegation(id, nonce));

        private IEnumerable<ConversationDocument> DelegationPanes(string projectId) => OpenProjectPanes(projectId)
            .Concat(_managedWorkspaceWorkers.Values.Where(worker => !worker.IsDisposed && worker.ProjectId == projectId));

        // A conversation can claim a foreground assignment without attaching it to the pane.
        private string ResolveManagedParentTaskId(ConversationDocument lead, string projectId) =>
            lead.ManagedTaskId ?? _mcpServer.Broker.GetMyActiveTask(lead.ManagedIdentity, projectId)?.Id;

        private ManagedDelegationResult DispatchManagedDelegation(string projectId, ManagedDelegationRequest request, string nonce)
        {
            var lead = FindDelegationLead(projectId, request.ParentConversationId, nonce);
            if (lead == null) return new(403, "forbidden", Error: "Use the local MCP server of the owning conversation in this project.");
            if (!lead.CanDelegateManagedTask) return new(403, "forbidden", Error: "Dispatch requires a Codex lead or an Antigravity conversation using a team lead profile.");
            bool automatic = ManagedDelegationPolicy.AutomaticLocal(request.ProfileId);
            if (!ManagedDelegationPolicy.ValidWorkloadClass(request.WorkloadClass) ||
                (request.WorkloadClass != null && !automatic))
                return new(400, "invalid-workload-class", Error: "Use routine, reasoning or mechanical with automatic local routing.");
            bool local = automatic || ManagedDelegationPolicy.IsLocalProfile(request.ProfileId);
            var profile = local ? ManagedDelegationPolicy.LocalProfile(request.ProfileId) : _mcpServer.Broker.GetProfile(request.ProfileId)?.Profile;
            if (profile == null) return new(404, "missing-profile", Error: "The requested profile is unavailable.");
            string provider = AiModelService.GetRuntimeProvider(profile);
            if (!ManagedDelegationPolicy.AllowsManagedRoute(lead.ManagedProvider, provider, profile))
                return new(400, "wrong-runtime", Error: "Choose an eligible profile for this lead and provider.");
            if (!ManagedDelegationPolicy.ProfileAvailableInProject(profile, projectId))
                return new(403, "forbidden", Error: "That profile is assigned to a different project.");

            var store = new ConversationStore();
            var previous = ManagedDelegationPolicy.FindRetry(store.ListMetadata(projectId, int.MaxValue), lead.ConversationId, request.TaskId);
            if (previous != null)
            {
                if (!ManagedDelegationPolicy.MatchesPreviousProfile(request.ProfileId, previous.ProfileId))
                    return new(409, "already-delegated", Error: "This lead already delegated that card. Inspect the original result before reassigning it.");
                return ManagedDelegationPolicy.Describe(previous, DelegationPanes(projectId)
                    .Any(pane => pane.ConversationId == previous.Id && pane.IsPendingDelegation), _mcpServer.Broker.GetTask(previous.TaskId ?? previous.LinkedTaskId));
            }

            var task = _mcpServer.Broker.GetTask(request.TaskId);
            string parentTaskId = ResolveManagedParentTaskId(lead, projectId);
            string taskError = ManagedDelegationPolicy.ValidateTask(task, projectId, parentTaskId, profile.Id);
            if (taskError != null) return new(409, "task-unavailable", Error: taskError);
            string mode = local ? ManagedDelegationPolicy.AdvisoryMode(task.Title) : null;
            if (automatic && mode == null)
                return new(409, "manual-selection", Error: "This title does not identify a supported read-only advisory task. Choose a specialist.");
            if (DelegationPanes(projectId).Any(pane => pane.ManagedTaskId == task.Id))
                return new(409, "task-unavailable", Error: "Another open conversation already holds this task.");
            var project = _sharedProjectDatabase.GetRichProject(projectId);
            string directory = string.IsNullOrWhiteSpace(project?.SourcePath) ? project?.Path : project.SourcePath;
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
                return new(409, "workspace-unavailable", Error: "The project's source folder is unavailable.");

            if (local && !ManagedDelegationPolicy.LocalAvailable(directory))
                return new(409, "workspace-unavailable", Error: "Local AI requires a registered source folder.");

            var session = new ConversationSession
            {
                ProjectId = projectId, ProjectName = project.Name, WorkingDirectory = Path.GetFullPath(directory),
                Provider = provider, ProfileId = profile.Id, Model = profile.PreferredModel,
                Effort = profile.PreferredReasoningEffort, TaskId = local ? null : task.Id, LinkedTaskId = local ? task.Id : null, Title = task.Title, HasCustomTitle = true,
                Delegation = new ManagedDelegation { ParentConversationId = lead.ConversationId,
                    ParentIdentity = lead.ManagedIdentity, ParentTaskId = parentTaskId,
                    AgentWorkspace = true,
                    WorkloadClass = request.WorkloadClass }
            };
            ConversationDocument view = null;
            try
            {
#pragma warning disable CA2000 // DockPanel owns attached panes; failure disposes the unattached pane below.
                view = CreateConversation(project, TerminalKindHelper.ParseOrDefault(provider), profile.Id, session,
                    taskPrompt: local ? (mode ?? "/review") + " Answer the linked card using supplied evidence. Flag missing evidence. No actions or claims of completion." :
                        ConversationDocument.TaskRunPrompt(task) +
                        "\n\nReport the result, relevant local evidence paths, and checks actually performed. If you own this card and verified its requirements, mark it Done with the latest task revision and confirm the saved status before returning. If verification is outstanding, record what the lead needs to check on this card. Preserve the lead's task.",
                    taskRevision: local ? null : task.UpdatedAt);
#pragma warning restore CA2000
                view.ReserveManagedDelegation();
                if (session.Delegation.AgentWorkspace)
                {
                    _managedWorkspaceWorkers.Add(session.Id, view);
                    lead.TrackWorkspaceWorker(view, reveal: true);
                    var worker = view;
                    BeginInvoke(new Action(() => _ = worker.StartWorkspaceWorkerAsync()));
                }
                else
                {
                    var focused = _dockPanel.ActiveContent;
                    view.Show(_dockPanel, DockState.Document);
                    if (focused != null && !ReferenceEquals(focused, view)) focused.DockHandler.Activate();
                }
                SaveOpenConversations();
                return ManagedDelegationPolicy.Describe(session, open: true) with { Status = 202 };
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                _managedWorkspaceWorkers.Remove(session.Id);
                view?.Dispose();
                return new(409, "unavailable", Error: error.Message);
            }
        }

        private ManagedDelegationResult ReadManagedDelegation(string project, string parent, string child, string nonce, bool handled = false)
        {
            var lead = FindDelegationLead(project, parent, nonce);
            if (lead == null)
                return new(403, "forbidden", Error: "Use the owning lead's local MCP server to read this result.");
            if (!Guid.TryParseExact(child, "N", out _)) return new(400, "invalid-id", Error: "Use the conversation ID returned by delegate_task.");
            try
            {
                var store = new ConversationStore();
                var saved = store.LoadMetadata(child, project);
                if (!ManagedDelegationPolicy.Same(saved.Delegation?.ParentConversationId, parent))
                    return new(404, "unknown-delegation", Error: "No delegated assignment belongs to this conversation.");
                var worker = DelegationPanes(project).FirstOrDefault(pane => pane.ConversationId == saved.Id);
                bool pending = worker?.IsPendingDelegation == true;
                if (handled && !saved.Delegation.HandledUtc.HasValue)
                {
                    if (!ManagedDelegationPolicy.CanAcknowledge(saved, pending))
                        return new(409, "pending", Error: "The helper has not reached a terminal outcome.");
                    if (worker != null) worker.AcknowledgeManagedDelegation();
                    else
                    {
                        var ownership = store.AcquireOwnership(saved, includeTask: false);
                        try
                        {
                            var full = store.Load(child, project);
                            if (!ManagedDelegationPolicy.Same(full.Delegation?.ParentConversationId, parent))
                                return new(404, "unknown-delegation", Error: "No delegated assignment belongs to this conversation.");
                            ConversationDocument.SaveManagedAcknowledgement(store, full, open: false);
                        }
                        finally { foreach (var lockFile in ownership) lockFile.Dispose(); }
                    }
                    saved = store.LoadMetadata(child, project);
                    lead.RefreshManagedDelegations();
                }
                return ManagedDelegationPolicy.Describe(saved, pending,
                    _mcpServer.Broker.GetTask(saved.TaskId ?? saved.LinkedTaskId));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
            {
                return new(404, "unknown-delegation", Error: "No readable delegated assignment belongs to this conversation.");
            }
        }

        private ManagedUsageEnumeration EnumerateManagedUsage(string project, string parent, string nonce, int limit)
        {
            if (string.IsNullOrWhiteSpace(project) || !Guid.TryParseExact(parent, "N", out _) || limit is < 1 or > 100)
                return new(400, project, parent, null, null, "unknown", limit, false, "incomplete",
                    new[] { "invalid-scope-or-limit" }, Array.Empty<ManagedUsageSession>(), "The project, parent conversation or limit is invalid.");

            var lead = FindDelegationLead(project, parent, nonce);
            if (lead == null)
                return new(403, project, parent, null, null, "unknown", limit, false, "unknown",
                    new[] { "parent-or-nonce-not-authenticated" }, Array.Empty<ManagedUsageSession>(),
                    "Use the local MCP server of the owning conversation in this project.");

            const int sourceWindow = 1001;
            var store = new ConversationStore();
            var recent = store.ListMetadata(project, sourceWindow);
            bool sourceWindowCapped = recent.Count == sourceWindow;
            string parentTaskId = ResolveManagedParentTaskId(lead, project);
            var parentTask = string.IsNullOrWhiteSpace(parentTaskId) ? null : _mcpServer.Broker.GetTask(parentTaskId);
            return ManagedUsageEnumerationBuilder.Build(project, parent, parentTaskId, parentTask, recent,
                sourceWindowCapped, limit, _mcpServer.Broker.GetTask);
        }
    }
}
