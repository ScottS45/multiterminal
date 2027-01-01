using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private const string AntigravityProvider = "antigravity";
        private const string AntigravityPermission = "session/request_permission";
        private AntigravityConversationClient _antigravity;
        private readonly Dictionary<string, TaskCompletionSource<object>> _antigravityApprovals = new();
        // The async open owns the source. Stop and disposal only signal cancellation while it unwinds.
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2213", Justification = "EnsureAntigravityAsync disposes the opening token source in its finally block.")]
        private CancellationTokenSource _antigravityOpening;
        private string _antigravityInstructions;
        private bool _antigravityInstructionsSent;
        private bool _antigravityProjectToolsAttached;
        private IReadOnlySet<string> _antigravityManagedTools;
        private int? _antigravityDeniedAt;
        private JsonElement _antigravityContext;
        internal event Action AntigravityHistoryRequested;

        private async Task ConnectAntigravityFromComposerAsync(JsonElement request)
        {
            if (IsWorking) throw new InvalidOperationException("Wait for the current turn to finish before connecting.");
            ApplyConversationSelection(request);
            if (_session.Provider != AntigravityProvider) return;
            EnsureOwnership();
            _stopRequested = false;
            _working = true;
            SetStatus("Connecting to Antigravity…");
            try
            {
                await EnsureAntigravityAsync(RegisterIdentity());
                await ConfigureAntigravityAsync();
                _working = false;
                SetStatus("Ready · Antigravity ACP");
            }
            catch (Exception error) { HandleAntigravityFailure(error); }
        }

        private async Task EnsureAntigravityAsync(IReadOnlyDictionary<string, string> identity)
        {
            AntigravityConversationClient.CheckSubscriptionSettings();
            if (_antigravity != null) return;
            var client = new AntigravityConversationClient(_session.WorkingDirectory, HandleAntigravityRequestAsync);
            _antigravity = client;
            client.Notification += (method, value) => OnUi(() =>
            {
                if (ReferenceEquals(_antigravity, client)) ReceiveAntigravity(method, value);
            });
            client.CatalogChanged += catalog => OnUi(() =>
            {
                if (ReferenceEquals(_antigravity, client)) PublishAntigravityCatalog(catalog);
            });
            client.Failed += error => OnUi(() =>
            {
                if (ReferenceEquals(_antigravity, client) && !_working)
                    HandleAntigravityFailure(new IOException(error));
            });
            // The desktop and MCP process use the same snapshot for the entire session.
            var policy = AntigravityHelperPermissions.LoadManagedTools(Path.Combine(CodexEdition.RoamingRoot,
                "multiterminal", "mcp", "managed-scoped-tools.json"));
            _antigravityManagedTools = policy.Tools;
            // The same scoped broker and registration identity used by existing managed conversations.
            var server = new
            {
                name = "multiterminal",
                command = CodexConversationClient.FindExecutable("node.exe"),
                args = new[] { Path.Combine(CodexEdition.RoamingRoot, "multiterminal", "mcp", "index.js") },
                env = identity.Select(pair => new { name = pair.Key, value = pair.Value })
                    .Append(new { name = "MULTITERMINAL_MANAGED_ANTIGRAVITY", value = "1" })
                    .Append(new { name = "MULTITERMINAL_MANAGED_TOOL_MANIFEST", value = policy.Snapshot }).ToArray()
            };
            var servers = new List<object> { server };
            var tools = AntigravityProjectTools.Build(GetAntigravityProjectToolNames(),
                MemoryProjectWorkspace(), _session.WorkingDirectory);
            _antigravityProjectToolsAttached = tools != null;
            if (tools != null) servers.Add(tools);
            _broker.DebugLogService?.Info("Antigravity", $"Opening ACP conversation with {servers.Count} MCP server(s).");
            _antigravityInstructions = Instructions(nativeCodexRoles: false);
            _antigravityInstructions += "\n\nUse native read_file for project files and applicable AGENTS.md. MultiTerminal search_files and search_code both take the absolute directory in the path argument. Use a simple source glob, for example glob: *.html or *.cs. Prefer these tools for routine inspection. For scoped commands and .NET builds or tests, use MultiTerminal run_project_command with relative paths. Choose cmd for one Windows command line or dotnet for arguments to the private .NET SDK. The command runs offline in a private copy of the current workspace. Make lasting changes with the existing scoped project edit tools.";
            if (GetAntigravityProjectToolNames().Contains("clarion-assistant"))
                _antigravityInstructions += "\n\nFor Clarion work, use the available Clarion Assistant reference, project and symbol tools. For database tables and relationships, use MultiTerminal search_project_intelligence or project_dependency_impact with your registered projectId. Check the returned freshness and availability before relying on results.";
            if (WorkspaceParentId != null)
                _antigravityInstructions += "\n\nThis delegated assignment runs unattended. Use scoped MultiTerminal tools for project and task work. If a tool is declined, do not retry or work around that permission. Continue with an already authorized tool or return partial findings and the missing capability.";
            if (Environment.GetEnvironmentVariable("MULTITERMINAL_PUBLIC_WEBSITE_PROJECT") is { Length: > 0 } websiteProject && ProjectId == websiteProject)
                _antigravityInstructions += "\n\nFor authorized public Website review, use the MultiTerminal read_project_public_page tool. For rendered text, links or dimensions, pass a list of CSS selectors in the selectors argument. Omit selectors for source or sitemap paths.";
            using var opening = new CancellationTokenSource(TimeSpan.FromSeconds(35));
            _antigravityOpening = opening;
            try
            {
                string existing = _session.ThreadId;
                var token = opening.Token;
                await client.OpenAsync(_session.WorkingDirectory, existing, _antigravityInstructions, servers.ToArray(),
                    replayHistory: existing != null && _session.Messages.Count == 0, token,
                    eagerMcpServer: tools == null ? null : AntigravityProjectTools.Name);
                token.ThrowIfCancellationRequested();
                if (existing == null)
                {
                    _ownership.Add(_store.AcquireNativeThreadOwnership(client.SessionId, AntigravityProvider));
                    _session.ThreadId = client.SessionId;
                }
                _antigravityInstructionsSent = client.HasStandingInstructions;
                _dirty = true;
                SaveIfDirty();
                Post("antigravityConnected", new { threadId = _session.ThreadId });
            }
            finally { _antigravityOpening = null; }
        }

        private async Task ConfigureAntigravityAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await _antigravity.SelectAsync(_session.Model, _session.Effort, timeout.Token);
            var catalog = _antigravity.CurrentCatalog;
            _session.Model = catalog.Model;
            _session.Effort = catalog.Effort;
            _dirty = true;
            SaveIfDirty();
            PublishAntigravityCatalog(catalog, applied: true);
            PublishTeam();
        }

        private void PublishAntigravityCatalog(AntigravityConversationClient.Catalog catalog, bool applied = false) =>
            Post("antigravityCatalog", new
            {
                models = catalog.Models.Select(item => new { id = item.Id, displayName = item.DisplayName, vendor = item.Vendor }),
                efforts = catalog.Efforts.Select(item => new { id = item.Id, displayName = item.DisplayName }),
                model = catalog.Model, effort = catalog.Effort, canResume = catalog.CanResume, canList = catalog.CanList,
                account = catalog.Account, commands = catalog.Commands.Select(item => new { name = item.Name, description = item.Description, hint = item.Hint }), applied
            });

        private async Task<string> RunAntigravityTurnAsync(string text, IReadOnlyList<ConversationAttachment> attachments, string taskId)
        {
            var client = _antigravity;
            string turnId = "agy-" + Guid.NewGuid().ToString("N");
            var baseline = _antigravityTaskBaseline;
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var assignment = (TaskId: taskId, _session.Model, _session.Effort);
            HandleNotification("turn/started", JsonSerializer.SerializeToElement(new { turn = new { id = turnId } }));
            _antigravityDeniedAt = null;
            var prompt = client.SendAsync(text, _antigravityInstructionsSent ? null : _antigravityInstructions, attachments, turnId);
            // Publish steering availability after the ACP client starts the prompt.
            SetStatus(_status);
            string stopReason = await prompt;
            if (!ReferenceEquals(client, _antigravity)) return null;
            _antigravityInstructionsSent = true;
            int? continuationAt = null;
            if (AntigravityHelperPermissions.ShouldContinue(stopReason, _antigravityDeniedAt, AntigravityAssistantLength(), _stopRequested))
            {
                // A denied operation can end an ACP prompt before the worker emits a result. Continue once in the same session.
                _antigravityDeniedAt = null;
                continuationAt = AntigravityAssistantLength();
                stopReason = await client.SendAsync("Continue the original assignment using only available authorized tools. Do not repeat or work around the declined operation. Return partial findings and the missing capability if necessary.",
                    null, [], turnId + "-continuation");
                if (!ReferenceEquals(client, _antigravity)) return null;
            }
            ClearAntigravityApprovals();
            string status = stopReason switch
            {
                "end_turn" => "completed",
                "cancelled" => "stopped",
                "max_tokens" => "Antigravity reached its output limit",
                "max_turn_requests" => "Antigravity reached its turn request limit",
                "refusal" => "Antigravity declined this request",
                _ => "Antigravity stopped: " + stopReason
            };
            string failure = AntigravityHelperPermissions.ShouldContinue(stopReason, continuationAt, AntigravityAssistantLength(), _stopRequested)
                ? "The helper could not continue with its permitted tools. Its partial work is available in Agent Workspace." : null;
            if (failure != null) FinishManagedDelegation(false, failure);
            HandleNotification("turn/completed", JsonSerializer.SerializeToElement(new { turn = new { id = turnId, status = failure ?? status } }));
            _ = ObserveAntigravityTaskAsync(assignment.TaskId, assignment.Model, assignment.Effort, elapsed.Elapsed, stopReason, baseline);
            return turnId;
        }

        private int AntigravityAssistantLength() => _session.Messages.Where(message => message.Role == "assistant")
            .Sum(message => message.Text?.Length ?? 0);

        private void ReceiveAntigravity(string method, JsonElement value)
        {
            if (method == "agy/plan")
                Post("leadProgress", new { id = String(value, "id"), kind = "Plan", text = String(value, "text"), replace = true });
            else if (method == "agy/usage")
            {
                _antigravityContext = value;
                Post("antigravityContext", value);
            }
            else if (method == "agy/replayUser")
            {
                string id = String(value, "itemId");
                var message = _session.Messages.FirstOrDefault(item => item.Id == id);
                if (message == null)
                {
                    message = new ConversationMessage { Id = id, Role = "user" };
                    _session.Messages.Add(message);
                }
                message.Text += String(value, "delta", "");
                _dirty = true;
                QueueStreamMessage(message);
            }
            else HandleNotification(method, value);
        }

        private HashSet<string> GetAntigravityProjectToolNames()
        {
            var names = _projectDatabase?.GetEnabledMcpServerNamesForProject(ProjectId)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Existing verified Clarion bindings support the Codex defaults unless the project explicitly disables Clarion.
            if (_projectDatabase?.GetProjectMcpServerEnabled(ProjectId, "clarion-assistant") == null
                && AntigravityProjectTools.HasClarionProjectBinding(MemoryProjectWorkspace()))
                names.Add("clarion-assistant");
            return names;
        }

        private Task<object> HandleAntigravityRequestAsync(string method, JsonElement parameters)
        {
            if (method != AntigravityPermission)
            {
                OnUi(() => Post("error", new { message = "Antigravity requested an interaction this client does not support: " + method }));
                throw new AcpRpcException(-32601, "MultiTerminal does not provide this ACP client interaction.");
            }
            var completion = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_disposing || IsDisposed) return Task.FromResult(AntigravityConversationClient.CancelledOutcome());
            OnUi(() =>
            {
                if (_stopRequested || _antigravity == null || !_working ||
                    String(parameters, "sessionId") != _antigravity.SessionId)
                {
                    completion.TrySetResult(AntigravityConversationClient.CancelledOutcome());
                    return;
                }
                if (_identity != null)
                {
                    var enabled = _antigravityProjectToolsAttached ? GetAntigravityProjectToolNames() : null;
                    string option = null;
                    string tool = null;
                    try
                    {
                        var assignment = _session.TaskId == null ? null : _broker.GetTask(_session.TaskId);
                        bool ownsTask = assignment?.Status == "in_progress" && assignment.ProjectId == ProjectId
                            && ManagedDelegationPolicy.Same(assignment.Assignee, _identity);
                        option = AntigravityHelperPermissions.ApprovalOption(parameters, _session.Id, _identity,
                            _registeredTerminalId, ProjectId, _session.TaskId, enabled, out tool,
                            id => _broker.GetTask(id)?.ProjectId, ownsTask, CanDelegateManagedTask, _antigravityManagedTools);
                        option ??= AntigravityFilePermissions.ApprovalOption(parameters, _session.WorkingDirectory,
                            MemoryProjectWorkspace(), ReadFolderAccess(), out tool);
                    }
                    catch (Exception error) when (error is System.Data.Common.DbException or JsonException or ArgumentException)
                    {
                        // Missing or invalid project grants fall through to the ordinary permission decision.
                        _broker.DebugLogService?.Info("Antigravity", "Could not resolve scoped tool permissions.");
                    }
                    if (option != null)
                    {
                        AntigravityApprovalAudit.TryRecord(parameters, ProjectId, _session.Id, _identity, "scoped_policy");
                        _broker.DebugLogService?.Info("Antigravity", $"Allowed scoped tool {tool} in conversation {_session.Id}.");
                        completion.TrySetResult(AntigravityHelperPermissions.Select(option));
                        return;
                    }
                }
                bool automaticApprovals = SettingsService.Default.GetAutoAllowAntigravityApprovals();
                string automaticOption = AntigravityHelperPermissions.UserAutomaticOption(parameters, automaticApprovals);
                if (automaticOption != null &&
                    AntigravityApprovalAudit.TryRecord(parameters, ProjectId, _session.Id, _identity, "user_setting"))
                {
                    completion.TrySetResult(AntigravityHelperPermissions.Select(automaticOption));
                    return;
                }
                if (WorkspaceParentId != null && !automaticApprovals)
                {
                    _antigravityDeniedAt = AntigravityAssistantLength();
                    _broker.DebugLogService?.Info("Antigravity", $"Declined a tool outside the unattended policy for task {_session.TaskId}.");
                    completion.TrySetResult(AntigravityHelperPermissions.Deny(parameters));
                    return;
                }
                string card = Guid.NewGuid().ToString("N");
                _antigravityApprovals[card] = completion;
                _approvals[card] = (default, method, parameters);
                Post("approval", new { id = card, kind = method, data = parameters });
                SetStatus("Waiting for permission · Antigravity");
            });
            return completion.Task;
        }

        private bool AnswerAntigravityApproval(string card, string decision)
        {
            if (!_antigravityApprovals.Remove(card, out var approval)) return false;
            var data = _approvals[card].Parameters;
            _approvals.Remove(card);
            string kind = decision == "accept" ? "allow_once" : "reject_once";
            var options = AntigravityConversationClient.Items(AntigravityConversationClient.Property(data, "options"));
            string selected = options.Where(item => String(item, "kind") == kind).Select(item => String(item, "optionId")).FirstOrDefault();
            approval.TrySetResult(selected == null ? AntigravityConversationClient.CancelledOutcome()
                : AntigravityHelperPermissions.Select(selected));
            Post("approvalResolved", new { id = card });
            SetStatus(_antigravityApprovals.Count == 0 ? "Working · Antigravity" : "Waiting for permission · Antigravity");
            return true;
        }

        private void ClearAntigravityApprovals()
        {
            foreach (var entry in _antigravityApprovals)
            {
                entry.Value.TrySetResult(AntigravityConversationClient.CancelledOutcome());
                _approvals.Remove(entry.Key);
                if (!_disposing) Post("approvalResolved", new { id = entry.Key });
            }
            _antigravityApprovals.Clear();
        }

        private async Task StopAntigravityAsync()
        {
            _antigravityOpening?.Cancel();
            ClearAntigravityApprovals();
            var client = _antigravity;
            if (client == null || _turnId == null) return;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await client.CancelAsync(timeout.Token); }
            catch (Exception error) { Post("error", new { message = "Antigravity stop is unconfirmed: " + error.Message }); }
        }

        private void DisconnectAntigravity()
        {
            _antigravityOpening?.Cancel();
            ClearAntigravityApprovals();
            var client = _antigravity;
            _antigravity = null;
            client?.Dispose();
            if (client != null && !_disposing) Post("antigravityDisconnected", new { });
        }

        private void HandleAntigravityFailure(Exception error)
        {
            if (_disposing) return;
            _broker.DebugLogService?.Warning("Antigravity", $"{error.GetType().Name} at {error.StackTrace}");
            if (_stopRequested)
            {
                DisconnectAntigravity();
                _working = false;
                if (_identity != null) _finishedTurnSucceeded = false;
                SetStatus("Stopped");
                return;
            }
            string message = error.Message;
            if (message.Contains("authenticat", StringComparison.OrdinalIgnoreCase) || message.Contains("sign in", StringComparison.OrdinalIgnoreCase))
                message += " Sign in to the installed CLI using agy acp --login and Continue with Google, then reconnect.";
            if (error is OperationCanceledException) message = "The Antigravity ACP connection timed out. Check the CLI and reconnect.";
            Fail(message);
        }
    }
}
