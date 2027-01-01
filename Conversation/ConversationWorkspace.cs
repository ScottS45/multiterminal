using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private readonly Dictionary<string, HelperTaskBinding> _pendingHelperBindings = new();

        // The header is supplied by get_task_detail for the currently owning lead.
        // Native sender/ancestry checks and the board revision make this a tracking receipt.
        internal static bool TryReadNativeAssignment(string prompt, out string taskId, out DateTime revision)
        {
            const string prefix = "MultiTerminal assignment: ";
            taskId = null;
            revision = default;
            string header = prompt?.Split('\n', 2)[0].TrimEnd('\r');
            if (header == null || !header.StartsWith(prefix, StringComparison.Ordinal)) return false;
            var fields = header.Substring(prefix.Length).Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length != 2 || !DateTimeOffset.TryParse(fields[1], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)) return false;
            taskId = fields[0];
            revision = time.UtcDateTime;
            return true;
        }

        private HelperTaskBinding ReadNativeAssignment(string helperId, string prompt)
        {
            if (string.IsNullOrEmpty(_identity) || !TryReadNativeAssignment(prompt, out var taskId, out var revision)) return null;
            var task = _broker.GetTask(taskId);
            var binding = new HelperTaskBinding { NativeThreadId = helperId, RootThreadId = _session.ThreadId,
                ProjectId = _project.Id, TaskId = taskId, ExpectedAssignee = _identity, ExpectedUpdatedAt = revision };
            return CurrentNativeAssignment(binding, task) ? binding : null;
        }

        internal static bool CurrentNativeAssignment(HelperTaskBinding binding, KanbanTask task) =>
            binding != null && task?.Status == "in_progress" && task.SubStatus is "active" or "queued" &&
            BindingMatches(binding, binding.RootThreadId, task.ProjectId, binding.NativeThreadId, task.Id, task.Assignee, task.UpdatedAt);

        private void ConfirmNativeAssignment(string helperId)
        {
            if (!_verifiedHelperIds.Contains(helperId) || !_pendingHelperBindings.Remove(helperId, out var binding)) return;
            if (binding.RootThreadId != _session.ThreadId || !CurrentNativeAssignment(binding, _broker.GetTask(binding.TaskId))) return;
            if (_session.HelperTaskIds.Any(link => link.Value == binding.TaskId && link.Key != helperId &&
                _helpers.TryGetValue(link.Key, out var other) && (HelperHasActiveExecution(String(other, "status")) ||
                    String(other, "status") is "submitted" or "disconnected" or "handoff required"))) return;
            _session.Helpers = new Dictionary<string, JsonElement>(_helpers);
            SaveHelperBinding(binding);
            PublishBoard();
        }

        private void SaveHelperBinding(HelperTaskBinding binding)
        {
            _session.HelperTaskBindings ??= new();
            var previous = _session.HelperTaskBindings.LastOrDefault(b => b.NativeThreadId == binding.NativeThreadId);
            if (!BindingMatches(previous, binding.RootThreadId, binding.ProjectId, binding.NativeThreadId,
                binding.TaskId, binding.ExpectedAssignee, binding.ExpectedUpdatedAt)) _session.HelperTaskBindings.Add(binding);
            _session.HelperTaskIds[binding.NativeThreadId] = binding.TaskId;
            _dirty = true;
            SaveIfDirty();
        }

        internal static string TaskRunPrompt(KanbanTask task)
        {
            string prompt = $"Continue Task Board assignment {task.Id}: {task.Title}\n\n{task.Description}";
            var checklist = task.GetChecklist();
            if (checklist.Count > 0)
                prompt += "\n\nTask checklist:\n" + string.Join("\n", checklist.Select(item => $"- [{item.Status}] {item.Item}"));
            var implementationChecklist = task.GetImplementationChecklist();
            if (implementationChecklist.Count > 0)
                prompt += "\n\nImplementation checklist:\n" + string.Join("\n", implementationChecklist.Select(item => $"- [{item.Status}] {item.Item}"));
            if (!string.IsNullOrWhiteSpace(task.ContinuationNotes)) prompt += "\n\nSaved continuation notes:\n" + task.ContinuationNotes;
            if (!string.IsNullOrWhiteSpace(task.ImplementationSummary)) prompt += "\n\nRecorded work:\n" + task.ImplementationSummary;
            if (!string.IsNullOrWhiteSpace(task.TestResults)) prompt += "\n\nRecorded verification:\n" + task.TestResults;
            return prompt + "\n\nRead the current task detail and project instructions. Continue outstanding authorized work from the recorded evidence and check current source where needed.";
        }

        private void PublishBoard(HelperMonitorDocument monitor = null)
        {
            var tasks = _broker.GetTasks(_project.Id).Where(task => task.ProjectId == _project.Id).ToList();
            var relationships = tasks.SelectMany(task =>
            {
                var result = _broker.GetRelationships(task.Id);
                if (!result.Success) throw new InvalidOperationException(result.Error);
                return result.Relationships;
            }).Select(link => new { source = link.SourceTaskId, target = link.TargetTaskId, type = link.Type }).ToList();
            Post("board", new
            {
                projectId = _project.Id,
                leadTaskId = _session.TaskId,
                leadThreadId = _session.ThreadId,
                leadIdentity = _identity,
                relationships,
                helperTaskIds = _session.HelperTaskIds.Concat(WorkspaceSessions().Where(worker => worker.TaskId != null)
                    .Select(worker => new KeyValuePair<string, string>(worker.Id, worker.TaskId)))
                    .ToDictionary(link => link.Key, link => link.Value),
                helperAssignments = _session.HelperTaskIds.Select(link =>
                {
                    var linkedTask = tasks.FirstOrDefault(task => task.Id == link.Value);
                    var hasHelper = _helpers.TryGetValue(link.Key, out var helper);
                    var helperName = hasHelper ? String(helper, "name") : null;
                    var binding = _session.HelperTaskBindings?.LastOrDefault(b => b.NativeThreadId == link.Key && b.TaskId == link.Value);
                    var valid = hasHelper && _verifiedHelperIds.Contains(link.Key) && linkedTask?.Status == "in_progress" && BindingMatches(binding, _session.ThreadId, _project.Id, link.Key, linkedTask?.Id, linkedTask?.Assignee, linkedTask?.UpdatedAt);
                    return new { nativeThreadId = link.Key, taskId = link.Value,
                        assignmentStatus = linkedTask?.Status ?? "unavailable", binding = valid ? "current (native ancestry verified)" : "stale / handoff required", expectedUpdatedAt = binding?.ExpectedUpdatedAt,
                        ownerNameMatches = linkedTask?.Assignee != null && helperName != null &&
                            string.Equals(linkedTask.Assignee, helperName, StringComparison.OrdinalIgnoreCase),
                        turnStatus = hasHelper ? String(helper, "turnStatus") : null };
                }),
                tasks = tasks.Select(task => new { id = task.Id, title = task.Title, description = task.Description, status = task.Status,
                    assignee = task.Assignee, priority = task.Priority, subStatus = task.SubStatus, updatedAt = task.UpdatedAt, continuationNotes = task.ContinuationNotes,
                    implementationSummary = task.ImplementationSummary, testResults = task.TestResults,
                    checklist = task.GetChecklist().Select(item => new { item = item.Item, status = item.Status }),
                    checklistGraph = System.Text.Json.JsonSerializer.SerializeToElement(
                        MultiTerminal.Services.ChecklistGraphBuilder.Build(task), MultiTerminal.Services.ChecklistGraphBuilder.ViewJsonOptions) })
            }, monitor);
        }

        internal static bool BindingMatches(HelperTaskBinding binding, string root, string project, string helper, string task, string owner, DateTime? revision)
        {
            return binding != null && Guid.TryParseExact(root, "D", out _) && Guid.TryParseExact(helper, "D", out _) && binding.RootThreadId == root &&
                binding.NativeThreadId == helper && binding.TaskId == task &&
                string.Equals(binding.ProjectId, project, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(owner) && string.Equals(binding.ExpectedAssignee, owner, StringComparison.OrdinalIgnoreCase) &&
                revision.HasValue && binding.ExpectedUpdatedAt.ToUniversalTime() == revision.Value.ToUniversalTime();
        }

        // Board mutations use the existing broker, preserving its workflow and validation.
        // A helper link is tracking metadata, never a grant of execution or completion.
        internal static void ValidateBoardRevision(string action, string expected, DateTime current)
        {
            if ((action is "status" or "link" or "assign" or "run") && expected == null)
                throw new InvalidOperationException("Refresh the task before changing or running the assignment.");
            if (expected == null) return;
            if (!DateTime.TryParse(expected, null, System.Globalization.DateTimeStyles.RoundtripKind, out var timestamp))
                throw new InvalidOperationException("The task revision is invalid. Refresh it before editing.");
            if (current.ToUniversalTime() != timestamp.ToUniversalTime())
                throw new InvalidOperationException("The task changed. Refresh it before editing.");
        }

        private void HandleBoardAction(JsonElement request)
        {
            string action = String(request, "action", "load");
            string requestId = String(request, "requestId");
            try
            {
                if (action == "load") { PublishBoard(); return; }
                string profileId = String(request, "profileId");
                if ((action == "create" || action == "assign" || action == "run") && !string.IsNullOrEmpty(profileId) && _broker.GetProfile(profileId)?.Success != true)
                    throw new InvalidOperationException("Choose an existing profile.");
                string id = String(request, "id");
                if (action == "create")
                {
                    string title = String(request, "title", "").Trim();
                    if (title.Length == 0 || title.Length > 300) throw new InvalidOperationException("Enter a task title of 1 to 300 characters.");
                    var created = _broker.CreateTask(title, String(request, "description", ""), "User", "todo", "normal", _project.Id);
                    if (!created.Success) throw new InvalidOperationException(created.Error);
                    id = created.TaskId;
                    // Preserve the created ID even if a later assignment fails; do not duplicate tasks on retry.
                    Post("boardResult", new { requestId, id, created = true });
                }
                var task = _broker.GetTask(id);
                if (task == null || task.ProjectId != _project.Id) throw new InvalidOperationException("This task does not belong to the current project.");
                string expected = String(request, "expectedUpdatedAt");
                ValidateBoardRevision(action, expected, task.UpdatedAt);
                if (action == "create" || action == "assign")
                {
                    if (task.Status != "todo") throw new InvalidOperationException("Assign is for To Do tasks. Finish or stop active work before returning it to To Do for handoff.");
                    using var ownership = _store.AcquireTaskOwnership(_project.Id, id);
                    var result = _broker.UpdateTaskAssignee(id, string.IsNullOrEmpty(profileId) ? null : profileId,
                        _project.Id, task.UpdatedAt);
                    if (!result.Success) throw new InvalidOperationException(result.Error);
                }
                else if (action == "status")
                {
                    string status = String(request, "status");
                    if (status != "todo" && status != "in_progress" && status != "done") throw new InvalidOperationException("Choose a supported task status.");
                    if (status == "todo" && _session.HelperTaskIds.Any(link => link.Value == id && _helpers.TryGetValue(link.Key, out var helper) &&
                        (HelperHasActiveExecution(String(helper, "status")) || String(helper, "status") is "submitted" or "disconnected" or "handoff required")))
                        throw new InvalidOperationException("Resolve the previous helper's execution before handing off this task.");
                    using var ownership = status == "todo" ? _store.AcquireTaskOwnership(_project.Id, id) : null;
                    var result = _broker.UpdateTaskStatus(id, status, _project.Id, task.Assignee, task.UpdatedAt);
                    if (!result.Success) throw new InvalidOperationException(result.Error);
                }
                else if (action == "link")
                {
                    string helperId = String(request, "helperId");
                    if (helperId == null || !_helpers.ContainsKey(helperId)) throw new InvalidOperationException("Choose a helper in this conversation.");
                    if (task.Status != "in_progress") throw new InvalidOperationException("Only an in-progress task can be linked to an active helper; completed and other tasks remain historical.");
                    var helperName = String(_helpers[helperId], "name");
                    bool legacyCompleted = String(_helpers[helperId], "status") == "completed" || String(_helpers[helperId], "previousStatus") == "completed";
                    bool alreadyLinked = _session.HelperTaskIds.TryGetValue(helperId, out var linkedTaskId) && linkedTaskId == id;
                    if (legacyCompleted && !alreadyLinked) throw new InvalidOperationException("Unbound completed helpers are historical and read-only.");
                    bool ownerMatches = !string.IsNullOrWhiteSpace(task.Assignee) &&
                        (string.Equals(_identity, task.Assignee, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(helperName, task.Assignee, StringComparison.OrdinalIgnoreCase));
                    if (!Guid.TryParseExact(helperId, "D", out _) || !Guid.TryParseExact(_session.ThreadId, "D", out _) || !_verifiedHelperIds.Contains(helperId) || !ownerMatches)
                        throw new InvalidOperationException("The verified helper must belong to the owning conversation or match the task owner.");
                    SaveHelperBinding(new HelperTaskBinding { NativeThreadId = helperId, RootThreadId = _session.ThreadId,
                        ProjectId = _project.Id, TaskId = id, ExpectedAssignee = task.Assignee, ExpectedUpdatedAt = task.UpdatedAt });
                }
                else if (action == "unlink")
                {
                    string helperId = String(request, "helperId");
                    if (helperId != null && _session.HelperTaskIds.TryGetValue(helperId, out var linked) && linked == id) _session.HelperTaskIds.Remove(helperId);
                    _dirty = true;
                }
                else if (action == "delegate")
                {
                    Post("draft", new { text = $"{TaskRunPrompt(task)}\n\nClaim the board task if available. Keep the board updated with actual progress, blockers and verified results." });
                }
                else if (action == "openHelper")
                {
                    string helperId = String(request, "helperId");
                    if (helperId == null || !_session.HelperTaskIds.TryGetValue(helperId, out var linkedTask) || linkedTask != id)
                        throw new InvalidOperationException("Choose a helper linked to this task.");
                    OpenHelperMonitor(helperId);
                }
                else if (action == "openLead")
                {
                    if (_session.TaskId == id || (task.Status == "done" && _session.PreviousTaskIds.Contains(id)) ||
                        (task.Status == "in_progress" && _identity != null &&
                        string.Equals(task.Assignee, _identity, StringComparison.OrdinalIgnoreCase))) Activate();
                    else
                    {
                        var session = _store.ListMetadata(_project.Id, int.MaxValue).FirstOrDefault(candidate =>
                            (candidate.TaskId == id || (task.Status == "done" && candidate.PreviousTaskIds.Contains(id))) &&
                            string.Equals(candidate.RegisteredIdentity, task.Assignee, StringComparison.OrdinalIgnoreCase));
                        if (session == null) throw new InvalidOperationException("There is no saved conversation for the current assignment.");
                        HistoryRequested?.Invoke(session.Id);
                    }
                }
                else if (action == "run")
                {
                    if (string.IsNullOrEmpty(profileId)) throw new InvalidOperationException("Choose a profile before running this task.");
                    if (task.Status != "todo") throw new InvalidOperationException("Run is available for To Do tasks. Do not duplicate active or completed work.");
                    var profile = _broker.GetProfile(profileId).Profile;
                    RunTaskRequested?.Invoke(id, profileId, Services.AiModelService.IsClaudeModel(profile.PreferredModel) ? "claude-code" : "codex");
                }
                else if (action != "create" && action != "assign") throw new InvalidOperationException("Unsupported task board action.");
                PublishBoard();
                Post("boardResult", new { requestId, id, success = true });
            }
            catch (Exception error)
            {
                Post("boardResult", new { requestId, error = error.Message, success = false });
                PublishBoard();
            }
        }
    }
}
