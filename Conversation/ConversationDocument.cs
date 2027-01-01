using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MultiTerminal.FilePreviewPanel;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Services;
using MultiTerminal.Terminal;
using WeifenLuo.WinFormsUI.Docking;
using Project = MultiTerminal.Models.Project;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument : DockContent
    {
        private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
        private ContextMenuStrip _artifactLinkMenu;
        private readonly MessageBroker _broker;
        private readonly Project _project;
        private readonly ProjectDatabase _projectDatabase;
        private CodexCliStatus _cliStatus = new("unchecked");
        private readonly string _projectImageRoot;
        private readonly ConversationStore _store;
        private readonly Dictionary<string, ConversationAttachment> _draftAttachments = new();
        private readonly Dictionary<string, (JsonElement Id, string Method, JsonElement Parameters)> _approvals = new();
        private readonly Dictionary<string, JsonElement> _helpers = new();
        private readonly HashSet<string> _verifiedHelperIds = new();
        private readonly Dictionary<string, int> _savedActivityIndices = new(StringComparer.Ordinal);
        private readonly Dictionary<string, HelperMonitorDocument> _monitors = new();
        private readonly string _nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        private const int HistoryPageSize = 100;
        private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 600 };
        private readonly System.Windows.Forms.Timer _streamTimer = new() { Interval = 45 };
        private readonly Stopwatch _leadElapsed = new();
        private readonly Dictionary<string, ConversationMessage> _pendingStreamMessages = new();
        private readonly List<(string Type, object Data, string HelperId)> _pendingStreamEvents = new();
        private int _historyStart;
        private bool _sessionDirty;
        private CodexConversationClient _codex;
        private NativeUsageReader.Snapshot _nativeUsage;
        private bool _nativeDiscoveryRunning;
        private bool _nativeUsageLoading;
        private bool _nativeUsageError;
        private List<FileStream> _ownership;
        private ClaudeConversationClient _claude;
        private ConversationSession _session;
        private string _identity;
        private string _registeredTerminalId;
        private string _turnId;
        internal TerminalTheme ActiveTheme { get; private set; } = TerminalTheme.Dark;
        private bool _ready;
        private bool _initializingView;
        private bool _working;
        private bool _threadReady;
        // During streaming this timer starts at most once per save interval. Idle panes schedule no saves.
        private bool _dirty
        {
            get => _sessionDirty;
            set
            {
                _sessionDirty = value;
                if (_disposing) return;
                if (value && !_saveTimer.Enabled) _saveTimer.Start();
                else if (!value) _saveTimer.Stop();
            }
        }
        private bool _disposing;
        private string _initialTaskPrompt;
        private DateTime? _initialTaskRevision;
        private string _status = "Ready";
        private Task _connecting;
        private List<CodexAgentRole> _agentRoles = new();
        private bool _stopRequested;
        private string _leadNativeWait;
        internal event Action MonitoringChanged;
        internal event Action CliStatusRequested;
        public event Action HomeRequested;
        public event Action TasksRequested;
        internal event Action ProjectSettingsRequested;
        internal event Action ProjectConversationsRequested;
        internal event Action ResolveConversationLockRequested;
        internal event Action<string, string> CompletionAvailable;
        private string _observedTaskStatus;
        private (string Heading, string Subject)? _pendingCompletion;
        public event Action<ConversationSession> NewConversationRequested;
        internal event Action<ConversationSession, string> ReplaceConversationRequested;
        private string _replacementDraft;
        public event Action TerminalRequested;
        public event Action<string> HistoryRequested;
        internal event Action<string, string, IReadOnlyList<(string Path, string Root)>> ArtifactRequested;
        public event Action<string> ArtifactFolderRequested;
        private readonly Dictionary<string, (string Path, string Root)> _inlineImages = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, (string Path, string Root)> _approvedLocalImages = new(StringComparer.Ordinal);
        public event Action<string, string, string> RunTaskRequested;
        public string ConversationId => _session.Id;
        public string ProjectId => _project.Id;
        public const string RestorePrefix = "MultiTerminal.Conversation:v1:";
        public string RestoreIdentity => RestorePrefix + _session.Id + ":" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(_project.Id));

        protected override string GetPersistString() => RestoreIdentity;

        public static bool TryParseRestoreIdentity(string identity, out string conversationId, out string projectId)
        {
            conversationId = null;
            projectId = null;
            if (identity == null || !identity.StartsWith(RestorePrefix, StringComparison.Ordinal)) return false;
            string[] parts = identity.Substring(RestorePrefix.Length).Split(':');
            if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out _)) return false;
            try { projectId = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(parts[1])); }
            catch (FormatException) { return false; }
            if (string.IsNullOrWhiteSpace(projectId)) return false;
            conversationId = parts[0];
            return true;
        }

        public void SaveForRestore()
        {
            // A passive duplicate view must never overwrite the active owner's recovery file.
            if (_ownership == null && File.Exists(Path.Combine(_store.Root, _session.Id + ".json"))) return;
            _store.Save(_session);
            _dirty = false;
        }

        internal static bool HelperHasActiveExecution(string status) => new[]
        {
            "running", "working", "pendingInit", "started", "inProgress", "waiting for user input", "waiting for approval"
        }.Contains(status);

        private bool HelpersActive => _helpers.Values.Any(helper => HelperHasActiveExecution(String(helper, "status")));
        private bool? _finishedTurnSucceeded;
        public bool IsWorking => _working || HelpersActive || _approvals.Count > 0 ||
            _session.CompactionContinuation?.State == "waiting-for-idle";

        public ConversationDocument(MessageBroker broker, Project project, TerminalKind kind, string profileId = null, ConversationSession saved = null, string taskId = null, string taskPrompt = null, DateTime? taskRevision = null, ProjectDatabase projectDatabase = null)
        {
            _broker = broker;
            _project = project;
            _projectDatabase = projectDatabase;
            _projectImageRoot = ArtifactPath.ReadProjectImageRoot(Path.Combine(CodexEdition.StateRoot, "artifact-image-roots.json"), project.Id);
            _store = new ConversationStore(historyDatabase: broker.TaskDb);
            _session = saved ?? new ConversationSession
            {
                ProjectId = project.Id, ProjectName = project.Name,
                WorkingDirectory = ResolveDirectory(project), ProfileId = profileId ?? ReadDefaultLead(),
                Provider = TerminalKindHelper.ToStorageString(kind), TaskId = taskId
            };
            if (saved == null && kind == TerminalKind.Codex && _session.ProfileId != null &&
                broker.GetProfile(_session.ProfileId)?.Profile is { RuntimeProvider: AntigravityProvider })
                _session.Provider = AntigravityProvider;
            _session.ProjectName = project.Name;
            if (!string.IsNullOrEmpty(_session.TaskId))
                _observedTaskStatus = broker.GetTask(_session.TaskId)?.Status;
            if (saved?.CompactionContinuation != null &&
                new[] { "observed", "waiting-for-idle", "submitted" }.Contains(saved.CompactionContinuation.State))
            {
                // A restarted client cannot infer whether an in-flight submission
                // reached the original thread. Preserve it for explicit recovery.
                saved.CompactionContinuation.State = "recovery-review:" + saved.CompactionContinuation.State;
                _dirty = true;
            }
            _initialTaskPrompt = taskPrompt;
            _initialTaskRevision = taskRevision;
            if (saved == null && taskPrompt != null && !string.IsNullOrWhiteSpace(_session.ProfileId) &&
                broker.GetProfile(_session.ProfileId)?.Profile is { } taskProfile)
            {
                _session.Model = taskProfile.PreferredModel;
                _session.Effort = taskProfile.PreferredReasoningEffort;
            }
            for (int index = 0; index < _session.Activities.Count; index++)
            {
                string id = String(_session.Activities[index], "id");
                if (!string.IsNullOrEmpty(id)) _savedActivityIndices.TryAdd(id, index);
            }
            foreach (var helper in _session.Helpers)
            {
                // Persisted worker activity is historical until this process receives live state.
                var state = helper.Value.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone());
                string savedStatus = String(helper.Value, "status");
                string previousStatus = String(helper.Value, "previousStatus");
                state["previousStatus"] = JsonSerializer.SerializeToElement(
                    new[] { "disconnected", "handoff required" }.Contains(savedStatus) && !string.IsNullOrEmpty(previousStatus)
                        ? previousStatus : savedStatus);
                state["status"] = JsonSerializer.SerializeToElement("disconnected");
                _helpers[helper.Key] = JsonSerializer.SerializeToElement(state);
            }
            UpdateTabTitle();
            DockAreas = DockAreas.Document | DockAreas.Float | DockAreas.DockLeft | DockAreas.DockRight | DockAreas.DockTop | DockAreas.DockBottom;
            Controls.Add(_webView);
            AddTaskDropTarget();
            SetTheme(ActiveTheme);
            _webView.WebMessageReceived += OnWebMessage;
            _broker.TasksUpdated += OnBoardTasksUpdated;
            CodexRateLimits.Changed += OnRateLimitsChanged;
            _helperIdleTimer.Tick += OnHelperIdleTimer;
            _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveIfDirty(); };
            _streamTimer.Tick += (_, _) => FlushStreamMessages();
            VisibleChanged += (_, _) =>
            {
                ApplyRendererMemoryTarget();
                if (!Visible) ReleaseDictation(notify: true);
            };
            Shown += (_, _) => ApplyRendererMemoryTarget();
            FormClosing += (_, args) =>
            {
                if (HasPendingWorkspaceWorker && !_disposing && args.CloseReason == CloseReason.UserClosing)
                {
                    args.Cancel = true;
                    MessageBox.Show(this, "A worker still has pending work. Finish or stop it from Agent Workspace first.",
                        "Close conversation", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                if (IsWorking && !_disposing && args.CloseReason == CloseReason.UserClosing &&
                    MessageBox.Show(this, "Stop the response and close this conversation? Your messages are saved.", "Close conversation", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                    args.Cancel = true;
            };
        }

        private static string ResolveDirectory(Project project)
        {
            string path = string.IsNullOrWhiteSpace(project.SourcePath) ? project.Path : project.SourcePath;
            if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)) throw new DirectoryNotFoundException("The project's working directory is unavailable.");
            return Path.GetFullPath(path);
        }

        // Match the host before navigation, then update the existing page in place during theme switches.
        internal void SetTheme(TerminalTheme theme)
        {
            ActiveTheme = theme;
            BackColor = theme.Background;
            _webView.DefaultBackgroundColor = BackColor;
            foreach (var monitor in _monitors.Values)
                monitor.SetTheme(theme);
            if (_ready) PublishTheme();
        }

        private void PublishTheme(HelperMonitorDocument monitor = null) => Post("theme", new
        {
            dark = ActiveTheme.IsDark,
            background = ColorTranslator.ToHtml(ActiveTheme.Background),
            foreground = ColorTranslator.ToHtml(ActiveTheme.Foreground),
            surface = ColorTranslator.ToHtml(ActiveTheme.ToolbarBackground),
            selection = ColorTranslator.ToHtml(ActiveTheme.SelectionBackground),
            selectionText = ColorTranslator.ToHtml(ActiveTheme.SelectionForeground)
        }, monitor);

        private async Task InitializeAsync()
        {
            if (_ready || _disposing || _initializingView || _webView.CoreWebView2 != null) return;
            _initializingView = true;
            try
            {
                var environment = await WebView2EnvironmentCache.GetEnvironmentAsync();
                if (_disposing) return;
                await _webView.EnsureCoreWebView2Async(environment);
                if (_disposing) return;
                ApplyRendererMemoryTarget();
                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping("conversation.local", Path.Combine(AppContext.BaseDirectory, "Conversation"), CoreWebView2HostResourceAccessKind.DenyCors);
                _webView.CoreWebView2.SetVirtualHostNameToFolderMapping("images.conversation.local", _store.AttachmentRoot, CoreWebView2HostResourceAccessKind.Allow);
                _webView.CoreWebView2.AddWebResourceRequestedFilter("https://artifact-images.local/inline-image/*",
                    CoreWebView2WebResourceContext.Image, CoreWebView2WebResourceRequestSourceKinds.Document);
                _webView.CoreWebView2.WebResourceRequested += (_, args) => ServeInlineImage(environment, args);
                _webView.CoreWebView2.NavigationStarting += (_, args) =>
                {
                    if (!args.Uri.StartsWith("https://conversation.local/", StringComparison.OrdinalIgnoreCase) && args.Uri != "about:blank") args.Cancel = true;
                };
                _webView.CoreWebView2.NewWindowRequested += (_, args) => { args.Handled = true; };
                _webView.CoreWebView2.Navigate("https://conversation.local/index.html?theme=" + (ActiveTheme.IsDark ? "dark" : "light"));
            }
            catch (Exception error)
            {
                if (!_disposing) MessageBox.Show(this, error.Message, "Conversation view", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            finally { _initializingView = false; }
        }

        private static string String(JsonElement value, string name, string fallback = null) => value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString() : fallback;
        private void OnUi(Action action)
        {
            if (_disposing || IsDisposed) return;
            try { if (InvokeRequired) BeginInvoke(action); else action(); }
            catch (Exception error) when (error is ObjectDisposedException || error is InvalidOperationException) { }
        }

        private void OnBoardTasksUpdated(object sender, List<KanbanTask> tasks)
        {
            // The broker publishes after persistence. Keep every open board in
            // sync without polling the database or starting model work.
            OnUi(() =>
            {
                if (!string.IsNullOrEmpty(_session.TaskId))
                {
                    var task = tasks.FirstOrDefault(item => item.Id == _session.TaskId && item.ProjectId == _project.Id);
                    if (_observedTaskStatus == "in_progress" && task?.Status == "done")
                    {
                        _pendingCompletion = ("Task completed", task.Title);
                        if (_session.FollowUpNeedsSignOff)
                        {
                            _session.FollowUpNeedsSignOff = false;
                            _dirty = true;
                        }
                    }
                    _observedTaskStatus = task?.Status;
                    PublishCompletionIfIdle();
                }
                if (_ready) PublishBoard();
                ScheduleHelperIdle();
                MonitoringChanged?.Invoke();
            });
        }

        private void PublishCompletionIfIdle()
        {
            if (IsWorking || _pendingCompletion is not { } pending) return;
            _pendingCompletion = null;
            CompletionAvailable?.Invoke(pending.Heading, pending.Subject);
        }

        internal void ApplyRendererMemoryTarget()
        {
            if (_disposing) return;
            bool visible = IsHandleCreated && Visible && Pane?.ActiveContent == this;
            if (_webView.CoreWebView2 is CoreWebView2 core)
            {
                // Keep initialized pages able to receive events while their native sessions work in the background.
                var level = visible ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
                if (core.MemoryUsageTargetLevel != level) core.MemoryUsageTargetLevel = level;
            }

            else if (visible)
            {
                _ = InitializeAsync();
            }

            foreach (var monitor in _monitors.Values) monitor.ApplyRendererMemoryTarget();
        }

        // Send the latest rendered version of a streamed message once per UI interval.
        // The native conversation receives and saves every delta independently.
        private void QueueStreamMessage(ConversationMessage message)
        {
            if ((!_ready && WorkspaceOutput == null) || _disposing) return;
            _pendingStreamMessages[message.Id] = message;
            if (!_streamTimer.Enabled) _streamTimer.Start();
        }

        private void FlushStreamMessages()
        {
            _streamTimer.Stop();
            FlushStreamEvents();
            if (_pendingStreamMessages.Count == 0) return;
            Post("messages", _pendingStreamMessages.Values.Select(MessageData));
            _pendingStreamMessages.Clear();
        }

        // Reasoning and helper deltas are ordered rather than replaced. Flush before control events
        // so start, completion, and approval messages stay in their original sequence.
        private void Post(string type, object data, HelperMonitorDocument monitor = null, string helperId = null)
        {
            if (monitor != null)
            {
                monitor.Post(type, data);
                return;
            }
            if (_disposing) return;
            if (WorkspaceOutput != null && type is ("message" or "messages" or "activity" or "status" or
                "workspaceWorkerState" or "approval" or "approvalResolved" or "approvalsCleared" or "questionAnswerFailed" or "leadEvent" or "error"))
                WorkspaceOutput.Invoke(this, type, JsonSerializer.SerializeToElement(data));
            if (!_ready || _webView.CoreWebView2 == null) return;
            if (type is "helperEvent" or "leadProgress" or "leadEvent")
            {
                _pendingStreamEvents.Add((type, data, helperId));
                if (_pendingStreamEvents.Count >= 192) FlushStreamEvents();
                if (!_streamTimer.Enabled) _streamTimer.Start();
                return;
            }

            FlushStreamEvents();
            string serialized = JsonSerializer.Serialize(new { type, data });
            _webView.CoreWebView2.PostWebMessageAsJson(serialized);
            // The helper window has no lead activity feed or composer.
            if (type is "message" or "messages" or "messageHistory" or "history" or "activity" or "bootstrap" or
                "draft" or "attachment" or "attachmentUploadResult" or "inlineImage" or "accepted" or "cliStatus" or "checkpointResult" or "dictationStatus" or "dictationText" or "messageFeedback") return;
            if (helperId != null)
            {
                if (_monitors.TryGetValue(helperId, out var helperMonitor)) helperMonitor.PostSerialized(serialized);
                return;
            }
            foreach (var openMonitor in _monitors.Values) openMonitor.PostSerialized(serialized);
        }

        private void FlushStreamEvents()
        {
            if (_pendingStreamEvents.Count == 0) return;
            var events = _pendingStreamEvents.Select(item => new { type = item.Type, data = item.Data });
            string packet = JsonSerializer.Serialize(new { type = "streamEvents", data = events });
            _webView.CoreWebView2.PostWebMessageAsJson(packet);
            if (_monitors.Count > 0)
            {
                foreach (var group in _pendingStreamEvents.Where(item => item.HelperId != null).GroupBy(item => item.HelperId))
                    if (_monitors.TryGetValue(group.Key, out var monitor))
                        monitor.Post("streamEvents", group.Select(item => new { type = item.Type, data = item.Data }));
            }

            _pendingStreamEvents.Clear();
        }

        private object AttachmentData(ConversationAttachment image) => new
        {
            id = image.Id, name = image.Name,
            preview = image.IsInlineImage && _store.OwnsAttachment(image) ? "https://images.conversation.local/" + Uri.EscapeDataString(Path.GetFileName(image.Path)) : null
        };

        private object MessageData(ConversationMessage message) => new
        {
            id = message.Id, role = message.Role, text = message.Text,
            canSendFeedback = _session.Provider == "codex" && message.FeedbackTurnId != null,
            submittedFeedback = message.SubmittedFeedback,
            attachments = message.Attachments.Select(AttachmentData).ToArray()
        };

        private void Bootstrap(HelperMonitorDocument monitor = null)
        {
            PublishTheme(monitor);
            if (monitor == null) Post("cliStatus", _cliStatus.ToView());
            var profiles = (_broker.ListProfiles().Profiles ?? new List<TeamMemberProfile>())
                .Where(profile => !ManagedDelegationPolicy.IsLocalProfile(profile.Id));
            var localProfiles = ManagedDelegationPolicy.LocalAvailable(_session.WorkingDirectory)
                ? ManagedDelegationPolicy.LocalProfiles() : [];
            Post("bootstrap", new
            {
                project = new { id = _project.Id, name = _project.Name },
                session = new { id = _session.Id, threadId = _session.ThreadId, providerLocked = _session.Messages.Count > 0, title = _session.Title, provider = _session.Provider, profileId = _session.ProfileId, model = _session.Model, effort = _session.Effort, taskId = _session.TaskId ?? _session.LinkedTaskId },
                localProfiles = localProfiles.Select(profile => new { id = profile.Id, name = profile.DisplayName,
                    role = profile.Role, model = profile.PreferredModel, effort = profile.PreferredReasoningEffort }),
                profiles = profiles.Select(profile => new { id = profile.Id, name = profile.DisplayName ?? profile.Id, role = profile.Role, bio = profile.Bio, skills = profile.GetSkills(), interests = profile.GetInterests(), model = profile.PreferredModel, effort = profile.PreferredReasoningEffort, runtime = AiModelService.GetRuntimeProvider(profile), isTeamLead = profile.IsTeamLead,
                    guide = CodexAgentProfileService.Guide(profile), recommended = CodexAgentProfileService.Recommended(profile, _project.Name) }),
                models = AiModelService.GetCodexModels(),
                working = IsWorking,
                leadWorking = _working,
                leadElapsedMs = _leadElapsed.ElapsedMilliseconds,
                status = _status,
                canSteer = CanSteerLead,
                stopping = _stopRequested && IsWorking,
                autoCheckpoint = _session.AutoCheckpoint,
                feedbackReasons = _session.Provider == "codex" ? CodexFeedbackHandoff.Reasons : null
            }, monitor);
            if (monitor == null && _session.Provider == AntigravityProvider)
            {
                if (_antigravity != null) PublishAntigravityCatalog(_antigravity.CurrentCatalog);
                if (_antigravityContext.ValueKind == JsonValueKind.Object) Post("antigravityContext", _antigravityContext);
                Post("antigravityTaskUsage", _session.AntigravityTaskUsage);
            }
            PublishTeam(monitor);
            foreach (var worker in _workspaceWorkers.Values.Where(worker => monitor == null || monitor.MatchesHelper(worker.ConversationId)))
                PublishWorkspaceApprovals(worker, monitor);
            if (monitor == null && _workspaceRevealPending is string managedId)
            {
                _workspaceRevealPending = null;
                RevealWorkspaceWorker(managedId);
            }
            PublishUsage(monitor);
            if (monitor == null && _conversationGoal != null) Post("conversationGoal", _conversationGoal.ToView());
            PublishBoard(monitor);
            if (monitor != null)
            {
                foreach (var pending in _approvals)
                    if (monitor.MatchesHelper(String(pending.Value.Parameters, "threadId")))
                        Post("approval", new { id = pending.Key, kind = pending.Value.Method, data = pending.Value.Parameters }, monitor);
                return;
            }
            if (_session.CompactionContinuation != null &&
                (_session.CompactionContinuation.State == "delivery-unknown" ||
                 (_session.CompactionContinuation.State?.StartsWith("recovery-review:", StringComparison.Ordinal) ?? false)))
                Post("error", new { message = "A compaction continuation was interrupted or its delivery is unknown. Inspect the original thread and task before continuing." });
            foreach (var pending in _approvals) Post("approval", new { id = pending.Key, kind = pending.Value.Method, data = pending.Value.Parameters });
            foreach (var activity in _session.Activities) Post("activity", activity);
        }

        internal void SetCliStatus(CodexCliStatus status)
        {
            _cliStatus = status;
            Post("cliStatus", status.ToView());
        }

        private void SendMessageHistory(bool initial)
        {
            int end = initial ? _session.Messages.Count : _historyStart;
            if (!initial && end == 0) return;
            _historyStart = Math.Max(0, end - HistoryPageSize);
            var messages = _session.Messages.GetRange(_historyStart, end - _historyStart);
            Post("messageHistory", new { messages = messages.Select(MessageData), prepend = !initial, hasMore = _historyStart > 0 });
        }

        private async void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (!args.Source.StartsWith("https://conversation.local/", StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                using var document = JsonDocument.Parse(args.WebMessageAsJson);
                var root = document.RootElement;
                switch (String(root, "type"))
                {
                    case "ready":
                        _ready = true;
                        Bootstrap();
                        SendMessageHistory(initial: true);
                        if (_replacementDraft != null)
                        {
                            Post("composerDraft", new { text = _replacementDraft });
                            foreach (var attachment in _draftAttachments.Values)
                                Post("attachment", AttachmentData(attachment));
                            _replacementDraft = null;
                        }
                        _taskDropRendererReady?.TrySetResult(true);
                        _taskDropRendererReady = null;
                        await StartInitialAssignmentAsync();
                        break;
                    case "send": await SendAsync(root); break;
                    case "taskDrop": await ReceiveBrowserTaskDropAsync(String(root, "payload")); break;
                    case "connectAntigravity": await ConnectAntigravityFromComposerAsync(root); break;
                    case "connectChatGpt": await ConnectChatGptAsync(root); break;
                    case "openLinkedRuntime": OpenLinkedRuntime(String(root, "provider")); break;
                    case "antigravityHistory": AntigravityHistoryRequested?.Invoke(); break;
                    case "conversationCommand": await HandleConversationCommandAsync(root); break;
                    case "inspectMemory": await InspectMemoryAsync(root); break;
                    case "refreshUsage":
                        if (_session.Provider == "codex")
                        {
                            await RefreshNativeUsageAsync();
                            await CodexRateLimits.RefreshAsync(SettingsService.Default.GetCodexBinaryPath(), _threadReady ? _codex : null);
                        }
                        else if (_session.Provider == AntigravityProvider) await RefreshAntigravityUsageAsync();
                        break;
                    case "steer": await SteerLeadAsync(root); break;
                    case "checkpoint": await SaveLocalCheckpointAsync(); break;
                    case "checkpointConfig": _session.AutoCheckpoint = root.GetProperty("enabled").GetBoolean(); _dirty = true; break;
                    case "stop": await StopAsync(); break;
                    case "home": HomeRequested?.Invoke(); break;
                    case "cliStatus": CliStatusRequested?.Invoke(); break;
                    case "tasks": TasksRequested?.Invoke(); break;
                    case "new": NewConversationRequested?.Invoke(BuildNewConversation(root)); break;
                    case "terminal": TerminalRequested?.Invoke(); break;
                    case "history":
                        Post("history", _store.ListMetadata(_project.Id, int.MaxValue).Select(session =>
                            new { id = session.Id, title = session.Title, updatedUtc = session.UpdatedUtc, profileId = session.ProfileId, provider = session.Provider }));
                        Post("showHistory", new { });
                        break;
                    case "olderMessages": SendMessageHistory(initial: false); break;
                    case "rateMessage": await RateMessageAsync(root); break;
                    case "openHistory": HistoryRequested?.Invoke(String(root, "id")); break;
                    case "attachFiles": await ChooseFilesAsync(); break;
                    case "dictationStart": StartDictation(); break;
                    case "dictationStop": StopDictation(); break;
                    case "attachmentUpload": HandleAttachmentUpload(root); break;
                    case "removeAttachment": _draftAttachments.Remove(String(root, "id", "")); break;
                    case "approval": await AnswerApprovalAsync(root); break;
                    case "workspaceWorkerApproval": await AnswerWorkspaceWorkerApprovalAsync(root); break;
                    case "workspaceWorkerStop": await StopWorkspaceWorkerAsync(String(root, "id")); break;
                    case "answerQuestion": await AnswerQuestionAsync(root); break;
                    case "helper": await ReadHelperAsync(String(root, "id")); break;
                    case "dockHelper": OpenHelperMonitor(String(root, "id")); break;
                    case "closeHelperView": CloseHelperView(String(root, "id")); break;
                    case "dockBoard": TasksRequested?.Invoke(); break;
                    case "projectSettings": ProjectSettingsRequested?.Invoke(); break;
                    case "closeConversation": Close(); break;
                    case "resolveConversationLock": ResolveConversationLockRequested?.Invoke(); break;
                    case "renameConversation": RenameConversation(); break;
                    case "chooseTabColor": ChooseTabColor(); break;
                    case "clearTabColor": SetTabColor(null); break;
                    case "switchSpecialist": SwitchSpecialist(String(root, "profileId"), String(root, "draft", "")); break;
                    case "projectConversations": ProjectConversationsRequested?.Invoke(); break;
                    case "board": HandleBoardAction(root); break;
                    case "openReference":
                        ShowArtifactLinkMenu(_webView, root, error => Post("error", new { message = error.Message }));
                        break;
                    case "inlineImage": RegisterInlineImage(String(root, "target")); break;
                    case "copy": Clipboard.SetText(String(root, "text", "")); break;
                }
            }
            catch (Exception error) { Post("error", new { message = error.Message }); }
        }

        // Anchor the native menu to the view that received the click, including docked helpers.
        internal void ShowArtifactLinkMenu(WebView2 source, JsonElement request, Action<Exception> reportError)
        {
            string target = String(request, "target");
            if (string.IsNullOrWhiteSpace(target)) return;

            // The WebView request is disposed before a user can select a menu item.
            var references = request.TryGetProperty("imageReferences", out var images) ? images.Clone() : default;
            _artifactLinkMenu?.Dispose();
            _artifactLinkMenu = CreateArtifactLinkMenu(target, references, reportError);
            Point position = source.PointToClient(Cursor.Position);
            if (request.TryGetProperty("anchor", out var anchor) && anchor.ValueKind == JsonValueKind.Object &&
                anchor.TryGetProperty("x", out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out int left) &&
                anchor.TryGetProperty("y", out var y) && y.ValueKind == JsonValueKind.Number && y.TryGetInt32(out int bottom))
            {
                double scale = source.ZoomFactor * source.DeviceDpi / 96;
                position = new Point((int)Math.Clamp(left * scale, 0, source.ClientSize.Width),
                    (int)Math.Clamp(bottom * scale, 0, source.ClientSize.Height));
            }
            _artifactLinkMenu.Show(source, position);
        }

        internal ContextMenuStrip CreateArtifactLinkMenu(string target, JsonElement imageReferences, Action<Exception> reportError, Action<string> copyText = null)
        {
            var menu = new ContextMenuStrip();
            // Use the original reference, including any section or source line, rather than the renderer's placeholder.
            copyText ??= text => Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, text), true, 5, 100);
            void CopyLink() => copyText(target);
            void Add(string label, Action action) => menu.Items.Add(label, null, (_, _) =>
            {
                try { action(); }
                catch (Exception error) { reportError(error); }
            });

            if (Uri.TryCreate(target, UriKind.Absolute, out var link) && link.Scheme is "https" or "http" &&
                string.IsNullOrEmpty(link.UserInfo))
            {
                Add("Open in browser", () => OpenWithDefaultApp(link.AbsoluteUri));
                Add("Copy link", CopyLink);
                return menu;
            }

            string workspace = _session.WorkingDirectory;
            var (reference, fragment) = ArtifactPath.SplitHtmlSection(target);
            var (path, root) = ArtifactPath.ResolveConversationReference(workspace, _projectImageRoot, reference);
            if (path == null)
            {
                var approvedFiles = ArtifactPath.ReadProjectSourceFiles(Path.Combine(CodexEdition.StateRoot, "artifact-source-files.json"), _project.Id);
                (path, root) = ArtifactPath.ResolveApprovedSourceReference(approvedFiles, reference);
            }

            // Explicit menu actions retain access to clicked local files. Inline images keep their existing scope.
            if (path == null)
            {
                var location = ArtifactPath.ResolveLocalLinkCandidate(workspace, reference);
                if (location.IsDirectory)
                {
                    Add("Open in File Explorer", () => ArtifactFolderRequested?.Invoke(location.Path));
                    Add("Copy folder path", () => copyText(location.Path));
                    Add("Copy link", CopyLink);
                    return menu;
                }
                path = location.Path;
                root = path == null ? null : Path.GetDirectoryName(path);
            }

            bool recognized = path != null;
            path ??= ArtifactPath.ResolveExplorerFile(workspace, reference, requireContainment: false);
            if (path == null)
            {
                menu.Items.Add("Link target unavailable").Enabled = false;
                Add("Copy link", CopyLink);
                return menu;
            }

            void SelectInExplorer()
            {
                if (!ArtifactPath.ShowInExplorer(workspace, path, requireContainment: false))
                    throw new IOException("MultiTerminal couldn't find an available local file at this link.");
            }

            if (fragment != null && recognized && ArtifactPath.CanRenderPreview(path))
                Add("Open linked section in browser", () =>
                {
                    string current = ArtifactPath.ResolveLocalLinkCandidate(workspace, reference).Path;
                    if (!string.Equals(current, path, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("MultiTerminal couldn't find an available local file at this link.");
                    OpenWithDefaultApp(ArtifactPath.BuildHtmlSectionUri(path, fragment));
                });
            if (ArtifactPath.CanRenderPreview(path))
                Add(fragment == null ? "Preview in MultiTerminal" : "Preview whole file in MultiTerminal", () =>
                {
                    if (ArtifactPath.ImageMime(path) != null)
                        _approvedLocalImages[target] = (path, root);
                    PreviewConversationArtifact(path, root, imageReferences);
                });
            if (recognized && fragment == null)
                Add("Open in default app", () =>
                {
                    string current = ArtifactPath.ResolveLocalLinkCandidate(workspace, reference).Path;
                    if (!string.Equals(current, path, StringComparison.OrdinalIgnoreCase))
                        throw new IOException("MultiTerminal couldn't find an available local file at this link.");
                    try { OpenWithDefaultApp(path); }
                    catch (System.ComponentModel.Win32Exception) { SelectInExplorer(); }
                });
            Add("Show in File Explorer", SelectInExplorer);
            Add("Copy file path", () => copyText(path));
            Add("Copy link", CopyLink);
            return menu;
        }

        private static void OpenWithDefaultApp(string target)
        {
            using var process = Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }

        private void PreviewConversationArtifact(string path, string root, JsonElement references)
        {
            IReadOnlyList<(string Path, string Root)> images = null;
            if (ArtifactPath.ImageMime(path) != null && references.ValueKind == JsonValueKind.Array)
            {
                // The gallery uses project scope and files individually opened in this conversation.
                images = references.EnumerateArray()
                    .Where(reference => reference.ValueKind == JsonValueKind.String &&
                        ArtifactPath.ImageMime(reference.GetString()) != null)
                    .Select(reference => reference.GetString())
                    .Select(reference => _approvedLocalImages.TryGetValue(reference, out var approved) ? approved :
                        ArtifactPath.ResolveConversationReference(_session.WorkingDirectory, _projectImageRoot, reference))
                    .Where(image => image.Path != null)
                    .DistinctBy(image => image.Path, StringComparer.OrdinalIgnoreCase)
                    .ToArray();
                if (!images.Any(image => string.Equals(path, image.Path, StringComparison.OrdinalIgnoreCase)))
                    images = null;
            }
            ArtifactRequested?.Invoke(path, root, images);
        }

        // Each browser URL represents one approved file, with no directory mapping for project artifacts.
        private void RegisterInlineImage(string target)
        {
            if (string.IsNullOrWhiteSpace(target) || _inlineImages.Count >= 2048) return;
            var (path, root) = ArtifactPath.ResolveConversationReference(_session.WorkingDirectory, _projectImageRoot, target);
            if (path == null || ArtifactPath.ImageMime(path) == null) return;
            string id = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(path)));
            _inlineImages[id] = (path, root);
            Post("inlineImage", new { target, preview = "https://artifact-images.local/inline-image/" + id });
        }

        private void ServeInlineImage(CoreWebView2Environment environment, CoreWebView2WebResourceRequestedEventArgs args)
        {
            const string security = "Content-Security-Policy: sandbox; default-src 'none'\r\nX-Content-Type-Options: nosniff";
            string id = new Uri(args.Request.Uri).Segments.Last();
            if (_inlineImages.TryGetValue(id, out var file))
            {
                FileStream image = null;
                try
                {
                    image = ArtifactPath.OpenRead(file.Root, file.Path);
                    if (image.Length <= 20 * 1024 * 1024)
                    {
                        args.Response = environment.CreateWebResourceResponse(image, 200, "OK",
                            "Content-Type: " + ArtifactPath.ImageMime(file.Path) + "\r\n" + security);
                        // WebView2 owns the response stream after it is attached.
                        image = null;
                        return;
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                finally { image?.Dispose(); }
            }

            args.Response = environment.CreateWebResourceResponse(null, 404, "Not Found", security);
        }

        private Dictionary<string, string> RegisterIdentity()
        {
            if (_identity == null)
            {
                string requested = ResolveRegistrationIdentity(_session, _broker.GetTasks(_project.Id));
                bool isLead = !string.IsNullOrWhiteSpace(_session.ProfileId) && _broker.GetProfile(_session.ProfileId)?.Profile?.IsTeamLead == true;
                var registration = _broker.RegisterTerminalUnique(requested, out var resolved, _session.Id, isLead,
                    nonce: _nonce, requireExactName: true);
                if (!registration.Success)
                    throw new InvalidOperationException(registration.Error);
                _registeredTerminalId = registration.TerminalId;
                _identity = resolved;
                _session.RegisteredIdentity = resolved;
                _dirty = true;
            }
            return new Dictionary<string, string>
            {
                ["MULTITERMINAL_NAME"] = _identity,
                ["MULTITERMINAL_DOC_ID"] = _session.Id,
                ["MULTITERMINAL_PROJECT_ID"] = _project.Id,
                ["MULTITERMINAL_LAUNCH_NONCE"] = _nonce,
                ["MULTITERMINAL_CODEX_STATE"] = CodexEdition.StateRoot
            };
        }

        // Keep legacy owners for live work and for the completed card explicitly linked to this conversation.
        internal static string ResolveRegistrationIdentity(ConversationSession session, IEnumerable<KanbanTask> tasks)
        {
            string saved = session.RegisteredIdentity;
            if (!string.IsNullOrEmpty(saved) && !ConversationSession.IsRegistrationName(saved) &&
                tasks.Any(task => (task.Status == "in_progress" || (task.Status == "done" && task.Id == session.TaskId)) &&
                    string.Equals(task.ProjectId, session.ProjectId, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(task.Assignee, saved, StringComparison.OrdinalIgnoreCase)))
                return saved;

            return session.RegistrationName;
        }

        internal static string ProductionFolderInstructions(IReadOnlyList<string> folders,
            IReadOnlyDictionary<string, string> rules = null)
        {
            if (folders == null || folders.Count == 0) return "";
            var folderRules = rules?.Where(entry => !string.IsNullOrWhiteSpace(entry.Value))
                .ToDictionary(entry => entry.Key, entry => entry.Value);
            return "\n\nProduction folders for this project (absolute paths): " + JsonSerializer.Serialize(folders) + "\n"
                + "Use these folders read-only for audits, comparisons, and investigation. Keep the source path as the normal working directory. "
                + "If the user's message clearly asks you to make a change in a listed production folder, treat their request in context as authorization for that specific change. "
                + "Do not require the word implement or ask them to confirm the same request again. If the intended target is genuinely unclear, clarify it before writing. "
                + "Use the existing Codex and operating-system permission flow when required. Respect the owning project's restrictions. "
                + "Authorization for this change does not authorize other production changes or unrelated deployments."
                + (folderRules?.Count > 0 ? "\nRules for these folders: " + JsonSerializer.Serialize(folderRules) : "");
        }

        internal static string ProductionFolderInstructions(ProjectDatabase database, string projectId)
        {
            var folders = database?.GetProductionFolderRules(projectId);
            return ProductionFolderInstructions(folders?.Keys.ToArray(), folders);
        }

        private string ReadDefaultLead()
        {
            var project = _projectDatabase?.GetRichProject(_project.Id) ?? _project;
            return !string.IsNullOrWhiteSpace(project.TeamLead) && _broker.GetProfile(project.TeamLead)?.Success == true
                ? project.TeamLead : null;
        }

        private ConversationSession BuildNewConversation(JsonElement request)
        {
            bool explicitProfile = request.TryGetProperty("profileId", out var field);
            string defaultLead = explicitProfile ? null : ReadDefaultLead();
            string profile = explicitProfile ? field.GetString() : defaultLead ?? _session.ProfileId;
            var local = ManagedDelegationPolicy.LocalProfile(profile);
            if (local == null && !string.IsNullOrEmpty(profile) && _broker.GetProfile(profile)?.Success != true)
                throw new InvalidOperationException("Choose an existing profile.");
            string profileRuntime = local != null ? "local" : profile != null ? AiModelService.GetRuntimeProvider(_broker.GetProfile(profile)?.Profile) : null;

            // An ordinary new conversation takes the selected lead's model and effort at bootstrap.
            return new ConversationSession
            {
                ProjectId = _project.Id, ProjectName = _project.Name, WorkingDirectory = _session.WorkingDirectory,
                ProfileId = profile, Provider = TerminalKindHelper.Normalize(String(request, "provider", profileRuntime ?? _session.Provider)),
                Model = String(request, "model", !explicitProfile && defaultLead == null ? _session.Model : null),
                Effort = String(request, "effort", !explicitProfile && defaultLead == null ? _session.Effort : null)
            };
        }

        private IReadOnlyList<ProjectFolderAccess> ReadFolderAccess() =>
            _projectDatabase?.GetFolderAccess(ProjectId) ?? Array.Empty<ProjectFolderAccess>();

        private string Instructions(IReadOnlyList<ProjectFolderAccess> folderAccess = null, bool nativeCodexRoles = true)
        {
            var profile = string.IsNullOrWhiteSpace(_session.ProfileId) ? null : _broker.GetProfile(_session.ProfileId)?.Profile;
            string assignment = string.IsNullOrEmpty(_session.TaskId) ? "" :
                $"\n\nThis conversation is linked to Task Board card {_session.TaskId}. Record assignment work on the card while it is active under this conversation's ownership. If a follow-up reopens it, record the new verification and explicitly mark Done when it is complete. Keep the linked card while you own ongoing work, including work toward an active native Goal.";
            return $"You are {_identity}, working on {_project.Name} in {_session.WorkingDirectory}. Your MultiTerminal document ID is {_session.Id}. On the first turn register this actual name/document with the multiterminal MCP server and check your messages. Read the current project instructions and mandatory preflight before project work. Keep research/memory local and respect source, production, vehicle-phase and approval boundaries. Work only within the user's task authorization. Do not make up identity, tool results, completion or current source/schema facts.\n\n" + $"For project intelligence use project ID {_project.Id}. When relevant, use the scoped project-intelligence search, dependency and wiki MCP tools; retain evidence/currentness labels and use native project tools for unsupported capabilities. Reuse the lead's retrieved context rather than repeating provider queries in every helper.\n\n" + AiModelService.BuildProfileInstructions(profile)
                + "\n\n" + CodexPromptService.BoardGuidance
                + assignment
                + "\n\n" + CodexPromptService.DevelopmentGuidance
                + "\n\n" + CodexPromptService.CommonDelegationGuidance
                + ProductionFolderInstructions(_projectDatabase, ProjectId)
                + ProjectFolderAccess.Instructions(folderAccess ?? ReadFolderAccess())
                + (CanDelegateManagedTask ? "\n\nFor eligible managed assignments, use get_team_roster to check roles, configured models and effort. For authoritative independent card binding and duplicate dispatch protection, a Codex lead should use managed delegation for eligible configured Luna and Terra profiles. A Codex lead can select Gemini or Claude through Antigravity where disclosure is authorized. An Antigravity team lead can select a Codex specialist. Use delegate_task with a separate To Do card in this project and the exact profile ID. Put the bounded handoff on that card. For independent solution work, include objective and constraints and leave the lead's proposed solution out of the card. Keep ownership of your lead task. Check project data-sharing authorization and task tool requirements before sending context. Read the returned worker with get_delegation and verify its evidence. If a route is unavailable, use another eligible helper or continue with the technical reason." : "")
                + (nativeCodexRoles ? "\n\n" + CodexPromptService.NativeDelegationGuidance
                    + "\n\nSelect an available mt_* role by fit. Send one assignment per task at a time. Receive the result through native collaboration and reconcile it on the existing board. A helper turn ending does not complete the task. If a model change is needed, finish or stop the old helper before handing off to the new role. For a fresh conversation record continuation notes and evidence pointers before releasing the task." : "");
        }

        private async Task EnsureCodexConnectedAsync()
        {
            if (_connecting != null) { await _connecting; return; }
            if (_codex != null) return;
            _connecting = ConnectCodexAsync();
            try { await _connecting; }
            finally { _connecting = null; }
        }

        private async Task ConnectCodexAsync()
        {
            var identity = RegisterIdentity();
            _agentRoles = CodexAgentProfileService.Export(_broker.ListProfiles().Profiles ?? new List<TeamMemberProfile>(), _session.Id);
            _verifiedHelperIds.Clear();
            var client = new CodexConversationClient();
            _codex = client;
            client.Notification += (method, value) => OnUi(() => { if (ReferenceEquals(_codex, client)) HandleNotification(method, value); });
            client.ServerRequest += (id, method, value) => OnUi(() => { if (ReferenceEquals(_codex, client)) HandleApproval(id, method, value); });
            client.Failed += error => OnUi(() => { if (ReferenceEquals(_codex, client)) Fail(error); });
            try
            {
                // Project Settings can change while the pane is open, before its next Codex connection.
                int helperLimit = (_projectDatabase?.GetRichProject(ProjectId) ?? _project).EffectiveCodexHelperLimit;
                await client.StartAsync(SettingsService.Default.GetCodexBinaryPath(), _session.WorkingDirectory, identity, helperLimit, roles: _agentRoles);
            }
            catch { if (ReferenceEquals(_codex, client)) _codex = null; client.Dispose(); throw; }
        }

        private void UpdateTabTitle()
        {
            Text = !_session.HasCustomTitle && _session.Title == "New conversation"
                ? _project.Name + " · Conversation" : _session.Title;
            // Put the marker first so it survives title truncation on a crowded tab strip.
            bool working = IsWorking;
            string caption = working ? "● " + Text : Text;
            if (TabText != caption) TabText = caption;
            ToolTipText = working ? "Work in progress · " + Text : Text;
        }

        private ContextMenuStrip _tabMenu;
        internal Color? TabColor => _session.TabColorArgb is int argb ? Color.FromArgb(argb) : null;

        internal void ShowTabMenu(Control strip, Point location)
        {
            const string clearColor = "clearTabColor";
            if (_tabMenu == null)
            {
                _tabMenu = new ContextMenuStrip();
                _tabMenu.Items.Add("Rename tab…", null, (_, _) => RunTabMenuAction(RenameConversation));
                _tabMenu.Items.Add(new ToolStripSeparator());
                _tabMenu.Items.Add("Choose tab color…", null, (_, _) => RunTabMenuAction(ChooseTabColor));
                _tabMenu.Items.Add("Clear tab color", null, (_, _) => RunTabMenuAction(() => SetTabColor(null))).Name = clearColor;
            }
            _tabMenu.Items[clearColor].Enabled = TabColor.HasValue;
            _tabMenu.Show(strip, location);
        }

        private void RunTabMenuAction(Action action)
        {
            try { action(); }
            catch (Exception error) when (error is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, error.Message, "Conversation tab", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        private void ChooseTabColor()
        {
            using var picker = new ColorDialog { FullOpen = true, Color = TabColor ?? Color.Goldenrod };
            if (picker.ShowDialog(this) == DialogResult.OK) SetTabColor(picker.Color);
        }

        internal void SetTabColor(Color? color)
        {
            int? argb = color.HasValue ? Color.FromArgb(255, color.Value).ToArgb() : null;
            if (_session.TabColorArgb == argb) return;
            bool borrowed = _ownership == null;
            EnsureOwnership();
            var original = (_session.TabColorArgb, _session.UpdatedUtc);
            try
            {
                _session.TabColorArgb = argb;
                // Color changes use the same locked session write as titles. They do not require history reindexing.
                _store.Save(_session, indexHistory: false);
                _dirty = false;
                Pane?.TabStripControl.Invalidate();
            }
            catch
            {
                (_session.TabColorArgb, _session.UpdatedUtc) = original;
                throw;
            }
            finally { if (borrowed) ReleaseOwnership(); }
        }

        internal void ApplyProjectName(string name)
        {
            _project.Name = name;
            _session.ProjectName = name;
            if (_ownership != null) _dirty = true;
            UpdateTabTitle();
            Post("projectName", new { name });
        }

        private void RenameConversation()
        {
            using var dialog = new Dialogs.RenameTabDialog(_session.Title, ActiveTheme,
                "Rename conversation", "Conversation title", maxLength: 120);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            string title = dialog.NewName;
            if (title.Length == 0) throw new InvalidOperationException("Enter a conversation title.");
            bool borrowed = _ownership == null;
            EnsureOwnership();
            var original = (_session.Title, _session.HasCustomTitle, _session.UpdatedUtc);
            try
            {
                _session.Title = title;
                _session.HasCustomTitle = true;
                _store.Save(_session, indexHistory: !_working);
                _dirty = false;
                UpdateTabTitle();
            }
            catch
            {
                (_session.Title, _session.HasCustomTitle, _session.UpdatedUtc) = original;
                throw;
            }
            finally { if (borrowed) ReleaseOwnership(); }
        }

        internal static void MoveConversationTabTo(DockContent tab, IDockContent destination)
        {
            var pane = tab.Pane;
            if (pane == null || ReferenceEquals(tab, destination)) return;
            int from = pane.Contents.IndexOf(tab);
            int to = pane.Contents.IndexOf(destination);
            if (from < 0 || to < 0) return;
            // DockPanelSuite inserts before the requested slot and adjusts for the source removal.
            int target = to + (from < to ? 1 : 0);
            pane.SetContentIndex(tab, target == pane.Contents.Count ? -1 : target);
        }

        internal void CopyComposerDraftTo(ConversationDocument destination, string text)
        {
            destination._replacementDraft = text;
            foreach (var attachment in _draftAttachments)
                destination._draftAttachments.Add(attachment.Key, attachment.Value);
        }

        private void SwitchSpecialist(string profileId, string draft)
        {
            profileId = string.IsNullOrWhiteSpace(profileId) ? null : profileId;
            if (string.Equals(_session.ProfileId, profileId, StringComparison.OrdinalIgnoreCase)) return;
            if (IsWorking || HasPendingWorkspaceWorker || _connecting != null)
                throw new InvalidOperationException("Wait for the conversation and its helpers to finish before switching specialists.");

            var profile = profileId == null ? null : _broker.GetProfile(profileId)?.Profile;
            if (profileId != null && profile == null) throw new InvalidOperationException("Choose an existing specialist.");
            string runtime = profile == null ? _session.Provider : AiModelService.GetRuntimeProvider(profile);
            if (runtime != _session.Provider)
            {
                if (_session.TaskId != null && _broker.GetTask(_session.TaskId)?.Status == "in_progress")
                    throw new InvalidOperationException("This conversation still owns an active task. Use New conversation to run the other specialist alongside it.");
                EnsureAttachmentsReady();
                var next = BuildNewConversation(JsonSerializer.SerializeToElement(new
                {
                    profileId = profile.Id, provider = runtime, model = profile.PreferredModel,
                    effort = profile.PreferredReasoningEffort
                }));
                next.TabColorArgb = _session.TabColorArgb;
                ReplaceConversationRequested?.Invoke(next, draft);
                return;
            }
            bool borrowed = _ownership == null;
            EnsureOwnership();
            var original = (_session.ProfileId, _session.Model, _session.Effort, _session.UpdatedUtc);
            try
            {
                // A fresh app-server must resume the same thread with the new developer instructions.
                var previous = _codex;
                if (previous != null)
                {
                    _codex = null;
                    if (!previous.TerminateOwnedProcess())
                    {
                        _codex = previous;
                        throw new InvalidOperationException("The previous specialist connection did not close. Try again.");
                    }
                    previous.Dispose();
                    _threadReady = false;
                    _verifiedHelperIds.Clear();
                }

                _session.ProfileId = profile?.Id;
                if (_session.Provider == AntigravityProvider)
                {
                    DisconnectAntigravity();
                    _session.Model = profile?.PreferredModel;
                    _session.Effort = profile?.PreferredReasoningEffort;
                }
                else if (profile != null && AiModelService.GetRuntimeProvider(profile) == _session.Provider)
                {
                    _session.Model = profile.PreferredModel;
                    _session.Effort = AiModelService.NormalizeEffort(profile.PreferredReasoningEffort);
                }
                _store.Save(_session);
                _dirty = false;
                Post("specialistChanged", new { profileId = _session.ProfileId, model = _session.Model, effort = _session.Effort });
                PublishTeam();
            }
            catch
            {
                (_session.ProfileId, _session.Model, _session.Effort, _session.UpdatedUtc) = original;
                throw;
            }
            finally { if (borrowed) ReleaseOwnership(); }
        }

        private void EnsureOwnership(bool includeTask = true)
        {
            if (_ownership == null)
            {
                _ownership = _store.AcquireOwnership(_session, includeTask);
                try
                {
                    string path = Path.Combine(_store.Root, _session.Id + ".json");
                    if (File.Exists(path))
                    {
                        var saved = _store.Load(_session.Id, _project.Id);
                        if (!string.Equals(saved.ThreadId, _session.ThreadId, StringComparison.Ordinal) ||
                            !string.Equals(saved.TaskId, _session.TaskId, StringComparison.Ordinal) ||
                            saved.UpdatedUtc != _session.UpdatedUtc)
                            throw new InvalidOperationException("Conversation changed in another session. Reopen it to recover the latest state.");
                    }
                }
                catch { ReleaseOwnership(); throw; }
            }
            else if (includeTask && !string.IsNullOrEmpty(_session.TaskId))
                _store.EnsureTaskOwnership(_ownership, ProjectId, _session.TaskId);
        }

        private async Task<string> SendAsync(JsonElement request, bool external = false, System.Threading.CancellationToken deadline = default,
            API.Controllers.DesktopCodexController.Command desktopCommand = null)
        {
            if (_goalCommandRunning || _nativeCommandPanelOpen)
                throw new InvalidOperationException("Finish the current command before sending another message.");
            if (_working) throw new InvalidOperationException("Wait for the response or press Stop before sending another message.");
            EnsureAttachmentsReady();
            if (string.IsNullOrWhiteSpace(_session.WorkingDirectory) || !Directory.Exists(_session.WorkingDirectory))
                throw new DirectoryNotFoundException("The saved working folder is unavailable. You can still read this conversation's history.");
            _stopRequested = false;
            _pendingCompletion = null;
            string text = String(request, "text", "").Trim();
            var images = new List<ConversationAttachment>();
            if (request.TryGetProperty("attachments", out var selected))
                foreach (var id in selected.EnumerateArray())
                {
                    if (!_draftAttachments.TryGetValue(id.GetString() ?? "", out var image) || !_store.OwnsAttachment(image))
                        throw new InvalidOperationException("An attachment is no longer available. Attach it again.");
                    images.Add(image);
                }
            if (text.Length == 0 && images.Count == 0) return null;
            _finishedTurnSucceeded = null;
            if (_session.CompactionContinuation != null &&
                new[] { "observed", "waiting-for-idle" }.Contains(_session.CompactionContinuation.State))
                _session.CompactionContinuation.State = "superseded";
            _automaticContinuationUsed = false;
            _ownedTurnId = null;
            _leadNativeStatus = null;
            _userRequestedCompaction = CompactionEligibility.TryParseContextCommand(text, out _requestedNextAction);
            if (_userRequestedCompaction && _session.Provider == "codex" && images.Count != 0)
                throw new InvalidOperationException("Context compaction does not accept attachments.");
            if (_userRequestedCompaction && _session.Provider == "codex" &&
                (!string.IsNullOrEmpty(_requestedNextAction) && (string.IsNullOrEmpty(_session.ThreadId) || string.IsNullOrEmpty(_session.TaskId))))
                throw new InvalidOperationException("Continuing after compaction requires an existing conversation and assigned task.");
            // An explicit dispatch or goal continuation needs an executable card. Chat can keep an inactive card linked.
            bool allowConversationOnly = !_initialTaskRevision.HasValue &&
                _session.Delegation?.State != "queued" && string.IsNullOrEmpty(_requestedNextAction);
            EnsureOwnership(includeTask: !allowConversationOnly);
            if (desktopCommand == null) ApplyConversationSelection(request);
            // Keep the draft intact until this client can write to the native thread.
            void RecordSubmission()
            {
                BeginManagedDelegation();
                var user = new ConversationMessage { Role = "user", Text = text, Attachments = images };
                _session.Messages.Add(user);
                if (_session.Messages.Count == 1 && !_session.HasCustomTitle)
                    _session.Title = text.Length == 0 ? "Image conversation" : text.Substring(0, Math.Min(64, text.Length)).Replace('\n', ' ');
                UpdateTabTitle();
                foreach (var image in images) _draftAttachments.Remove(image.Id);
                _dirty = true;
                SaveIfDirty();
                Post("message", MessageData(user));
                if (!external) Post("accepted", new { messageId = user.Id, text, attachmentIds = images.Select(image => image.Id) });
            }
            _working = true;
            SetStatus("Connecting…");
            try
            {
                var identity = RegisterIdentity();
                bool taskReady = EnsureAssignedTaskReady(preparing: true, allowConversationOnly: allowConversationOnly);
                PublishTeam();
                if (_session.Provider == "codex")
                {
                    if (_desktopSettingsRead != null) await _desktopSettingsRead.WaitAsync(deadline);
                    var settings = desktopCommand == null ? default
                        : await ResolveDesktopTurnSettingsAsync(desktopCommand, deadline);
                    await EnsureCodexThreadReadyAsync(keepConfiguredSettings: desktopCommand != null);
                    if (_stopRequested) { _working = false; SetStatus("Stopped before starting a turn"); return null; }
                    SetStatus("Working");
                    if (_stopRequested || deadline.IsCancellationRequested)
                    {
                        _working = false;
                        SetStatus("Stopped before starting a turn");
                        return null;
                    }
                    taskReady = EnsureAssignedTaskReady(allowConversationOnly: allowConversationOnly);
                    RecordSubmission();
                    if (_userRequestedCompaction)
                    {
                        SetStatus("Compacting the original conversation");
                        await _codex.RequestAsync("thread/compact/start", new { threadId = _session.ThreadId });
                        return null;
                    }
                    // Codex turn/start also updates its idle settings. Restore the baseline on completion before another entry point uses it.
                    if (desktopCommand != null && (settings.Model != _session.Model || settings.Effort != _session.Effort))
                        _desktopSettingsToRestore = (_session.Model, _session.Effort);
                    _desktopSubmittedSettings = desktopCommand == null ? null : settings;
                    var turn = await _codex.SendAsync(_session, WithTaskCloseout(text, _session.TaskId, taskReady), images, settings.Model, settings.Effort);
                    string submittedTurnId = turn.GetProperty("turn").GetProperty("id").GetString();
                    if (_session.DesktopLastTurnId != submittedTurnId)
                    {
                        _turnId = submittedTurnId;
                        _ownedTurnId = submittedTurnId;
                        SetStatus("Working");
                        if (_stopRequested) await StopAsync();
                    }
                    return submittedTurnId;
                }
                else if (_session.Provider == AntigravityProvider)
                {
                    _userRequestedCompaction = false;
                    if (taskReady) StartLocalAntigravitySkillLookup(_broker.GetTask(_session.TaskId)?.Title);
                    await EnsureAntigravityAsync(identity);
                    await ConfigureAntigravityAsync();
                    if (taskReady && !_stopRequested && !deadline.IsCancellationRequested) await CaptureAntigravityTaskBaselineAsync();
                    if (_stopRequested || deadline.IsCancellationRequested)
                    {
                        _working = false;
                        SetStatus("Stopped before starting a turn");
                        return null;
                    }
                    taskReady = EnsureAssignedTaskReady(allowConversationOnly: allowConversationOnly);
                    RecordSubmission();
                    return await RunAntigravityTurnAsync(WithTaskCloseout(text, _session.TaskId, taskReady), images,
                        taskReady ? _session.TaskId : null);
                }
                else if (_session.Provider == TerminalKindHelper.LocalValue)
                {
                    if (images.Count != 0) throw new InvalidOperationException("Local AI accepts text only.");
                    if (_stopRequested || deadline.IsCancellationRequested)
                    {
                        _working = false;
                        SetStatus("Stopped");
                        return null;
                    }
                    RecordSubmission();
                    return await RunLocalTurnAsync(deadline);
                }
                else if (_session.Provider == TerminalKindHelper.ChatGptValue)
                {
                    foreach (var message in _session.Messages) ChatGptMessageText(message);
                    foreach (var attachment in images)
                        ChatGptMessageText(new ConversationMessage { Text = "", Attachments = new() { attachment } });
                    await EnsureChatGptAsync();
                    if (_stopRequested || deadline.IsCancellationRequested)
                    {
                        _working = false;
                        SetStatus("Stopped before starting a turn");
                        return null;
                    }
                    RecordSubmission();
                    return await RunChatGptTurnAsync();
                }
                else
                {
                    _claude?.Dispose();
                    _claude = new ClaudeConversationClient();
                    _claude.Notification += (method, value) => OnUi(() => HandleNotification(method, value));
                    _claude.SessionIdentified += id => OnUi(() => { _session.ThreadId = id; _dirty = true; });
                    _claude.Failed += error => OnUi(() => Fail(error));
                    SetStatus("Working · Claude plan mode");
                    if (_stopRequested || deadline.IsCancellationRequested)
                    {
                        _working = false;
                        SetStatus("Stopped before starting a turn");
                        return null;
                    }
                    taskReady = EnsureAssignedTaskReady(allowConversationOnly: allowConversationOnly);
                    RecordSubmission();
                    var conversation = _session;
                    var assignment = conversation.TaskId;
                    var started = DateTimeOffset.UtcNow;
                    var timer = Stopwatch.StartNew();
                    IReadOnlyList<ClaudeResultUsage> usage = Array.Empty<ClaudeResultUsage>();
                    try
                    {
                        usage = await _claude.SendAsync(conversation, Instructions(),
                            WithTaskCloseout(text, assignment, taskReady), images, identity);
                    }
                    finally
                    {
                        if (ClaudeUsageObservation.Record(conversation, assignment, started, timer.Elapsed, usage))
                        {
                            _dirty = true;
                            SaveIfDirty();
                            PublishUsage();
                        }
                    }
                }
            }
            catch (DesktopModelSelectionException)
            {
                _working = false;
                SetStatus("Ready");
                throw;
            }
            catch (Exception error)
            {
                if (_session.Provider == AntigravityProvider) HandleAntigravityFailure(error);
                else if (_stopRequested && _codex == null) { _working = false; SetStatus("Stopped"); }
                else Fail(error.Message.Contains("already has an active writer", StringComparison.OrdinalIgnoreCase)
                    ? "Another Codex client still owns this conversation. Use More > Resolve conversation lock to check open MultiTerminal tabs. If Codex Desktop or another client owns it, continue there or fully exit that client before retrying."
                    : error.Message);
                if (external) throw;
            }
            return null;
        }

        // Resumed provider threads can retain older instructions. Refresh the board guidance on each assigned turn.
        internal static string WithTaskCloseout(string text, string taskId, bool taskReady = true)
        {
            if (string.IsNullOrEmpty(taskId)) return text;
            if (!taskReady)
                return text + $"\n\nCard {taskId} remains linked for context. Answer in this conversation. The card is not active under this conversation's ownership. Do not claim, activate, update, or complete it as part of this turn.";
            return text + $"\n\nTask Board guidance for card {taskId}.\n\n" + CodexPromptService.TaskLifecycleGuidance;
        }

        private void ApplyConversationSelection(JsonElement request)
        {
            string profileId = String(request, "profileId");
            bool localWorker = _session.Provider == "local" && _session.Delegation != null &&
                ManagedDelegationPolicy.IsLocalProfile(_session.ProfileId) && !string.IsNullOrEmpty(_session.LinkedTaskId);
            if (localWorker && (profileId != _session.ProfileId || String(request, "provider") != "local"))
                throw new InvalidOperationException("Local reviews cannot change runtime.");
            var profile = ManagedDelegationPolicy.IsLocalProfile(profileId) ? ManagedDelegationPolicy.LocalProfile(profileId) :
                string.IsNullOrWhiteSpace(profileId) ? null : _broker.GetProfile(profileId)?.Profile;
            if (_session.Messages.Count == 0 && string.IsNullOrEmpty(_session.ThreadId))
            {
                if (!string.IsNullOrWhiteSpace(profileId) && profile == null) throw new InvalidOperationException("Choose an existing profile.");
                string provider = TerminalKindHelper.Normalize(String(request, "provider", _session.Provider));
                if (provider == TerminalKindHelper.LocalValue && (!string.IsNullOrEmpty(_session.TaskId) || (_session.Delegation != null && !localWorker)))
                    throw new InvalidOperationException("Use Review with Qwen4 to keep the current task owner.");
                if (provider == TerminalKindHelper.ChatGptValue && !string.IsNullOrEmpty(_session.TaskId))
                    throw new InvalidOperationException("Open the linked ChatGPT conversation to discuss this task without changing its owner.");
                if (!AiModelService.AllowsConversationRuntime(profile, provider))
                    throw new InvalidOperationException("Choose a coding runtime for this specialist or use a general assistant.");
                if (provider != _session.Provider) { _session.Model = null; _session.Effort = null; }
                _session.ProfileId = profileId;
                _session.Provider = provider;
            }
            else if (profileId != _session.ProfileId || String(request, "provider", _session.Provider) != _session.Provider)
                throw new InvalidOperationException("Start a new conversation to change its profile or AI client.");
            string model = String(request, "model", _session.Delegation != null ? _session.Model :
                _session.Model ?? AiModelService.PreferredConversationModel(profile, _session.Provider));
            string profileEffort = AiModelService.GetRuntimeProvider(profile) == _session.Provider ? profile?.PreferredReasoningEffort : null;
            string effort = String(request, "effort", _session.Delegation != null ? _session.Effort : _session.Effort ?? profileEffort);
            if (_session.Provider == TerminalKindHelper.LocalValue)
            {
                model = profile?.PreferredModel ?? ManagedDelegationPolicy.LocalReviewer().PreferredModel;
                effort = profile?.PreferredReasoningEffort ?? "low";
            }
            _session.Model = string.IsNullOrWhiteSpace(model) ? null : model;
            _session.Effort = _session.Provider == AntigravityProvider ? effort : AiModelService.NormalizeEffort(effort);
            if (_session.Provider == "codex")
            {
                if (string.IsNullOrEmpty(_session.Model)) _session.Model = SettingsService.Default.GetCodexModel();
                if (AiModelService.IsClaudeModel(_session.Model)) throw new InvalidOperationException("Choose a Codex model for this conversation.");
                var selectedModel = AiModelService.GetCodexModels().FirstOrDefault(model => model.Id == _session.Model);
                var supportedEfforts = selectedModel?.ReasoningEfforts;
                if (string.IsNullOrEmpty(_session.Effort))
                {
                    var configuredEffort = AiModelService.NormalizeEffort(SettingsService.Default.GetCodexEffort());
                    if (supportedEfforts == null || supportedEfforts.Contains(configuredEffort)) _session.Effort = configuredEffort;
                }
                if (supportedEfforts is { Length: > 0 } && _session.Effort != null && !supportedEfforts.Contains(_session.Effort))
                    throw new InvalidOperationException("Choose a reasoning strength supported by this model.");
            }
            else if (_session.Provider == "claude-code" && !string.IsNullOrEmpty(_session.Model) && !AiModelService.IsClaudeModel(_session.Model))
                throw new InvalidOperationException("Choose a Claude model for this conversation.");
        }

        private async Task EnsureCodexThreadReadyAsync(bool openingNativeMenu = false, bool keepConfiguredSettings = false)
        {
            await EnsureCodexConnectedAsync();
            if (_threadReady || _stopRequested) return;
            string originalThreadId = _session.ThreadId;
            if (!string.IsNullOrEmpty(originalThreadId))
            {
                var existing = await _codex.RequestAsync("thread/read", new { threadId = originalThreadId, includeTurns = false });
                var existingThread = existing.GetProperty("thread");
                if (String(existingThread, "id") != originalThreadId)
                    throw new InvalidOperationException("Native thread identity does not match the saved conversation.");
                if (existingThread.TryGetProperty("status", out var nativeStatus) && String(nativeStatus, "type") == "active")
                    throw new InvalidOperationException("The original native thread is still active. Wait for it to finish or explicitly hand it off before continuing.");
                try
                {
                    UpdateConversationGoal(await ReadConversationGoalAsync(_codex, originalThreadId));
                }
                catch (InvalidOperationException) when (_conversationGoal == null)
                {
                    // A build without Goals can still resume ordinary conversations.
                }
                if (_conversationGoal?.Status == "active")
                {
                    if (openingNativeMenu)
                        throw new InvalidOperationException("This thread has an active goal. Pause it before opening the native menu.");
                    EnsureAssignedTaskReady(startingGoal: true);
                }
            }
            if (_stopRequested) return;
            var folderAccess = ReadFolderAccess();
            var started = await _codex.StartThreadAsync(_session, Instructions(folderAccess), folderAccess);
            string returnedThreadId = started.GetProperty("thread").GetProperty("id").GetString();
            if (!string.IsNullOrEmpty(originalThreadId) && returnedThreadId != originalThreadId)
                throw new InvalidOperationException("Native resume returned a different thread. The saved identity was preserved; explicit handoff is required.");
            if (string.IsNullOrEmpty(originalThreadId) &&
                ((_session.Model != null && String(started, "model", keepConfiguredSettings ? null : _session.Model) != _session.Model) ||
                 (_session.Effort != null && String(started, "reasoningEffort", keepConfiguredSettings ? null : _session.Effort) != _session.Effort)))
                throw new InvalidOperationException("Codex reported a different model or reasoning setting. No prompt was submitted.");
            if (string.IsNullOrEmpty(originalThreadId))
                _ownership.Add(_store.AcquireNativeThreadOwnership(returnedThreadId));
            _session.ThreadId = returnedThreadId;
            _desktopRolloutPath = String(started.GetProperty("thread"), "path");
            if (!keepConfiguredSettings)
            {
                _session.Model = String(started, "model", _session.Model);
                _session.Effort = String(started, "reasoningEffort", _session.Effort);
            }
            _threadReady = true;
            _dirty = true;
            SaveIfDirty();
            Post("configuration", new { model = _session.Model, effort = _session.Effort });
            ScheduleCompletedGoalClear();
            if (!string.IsNullOrEmpty(originalThreadId))
                foreach (string helperId in _helpers.Keys.ToArray()) _ = RefreshHelperMetadataAsync(helperId);
        }

        private ConversationMessage Assistant(string id)
        {
            var message = _session.Messages.FirstOrDefault(item => item.Id == id);
            if (message != null) return message;
            message = new ConversationMessage { Id = id, Role = "assistant" };
            _session.Messages.Add(message);
            return message;
        }

        private bool EnsureAssignedTaskReady(bool preparing = false, bool startingGoal = false, bool allowConversationOnly = false)
        {
            if (_initialTaskRevision.HasValue)
            {
                var task = _broker.GetTask(_session.TaskId);
                if (task?.Status != "todo" || task.UpdatedAt.ToUniversalTime() != _initialTaskRevision.Value.ToUniversalTime())
                    throw new InvalidOperationException("The task changed before dispatch. Close this pane and run the current board assignment.");
                // An explicit Run of a To Do card converts its profile selection into the conversation's actual task owner.
                if (!string.IsNullOrEmpty(task.Assignee) && string.Equals(task.Assignee, _session.ProfileId, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(task.Assignee, _identity, StringComparison.OrdinalIgnoreCase))
                {
                    var assigned = _broker.UpdateTaskAssignee(task.Id, _identity, _project.Id, task.UpdatedAt);
                    if (!assigned.Success) throw new InvalidOperationException(assigned.Error);
                }
                _initialTaskRevision = null;
            }
            SetTaskActiveResult Reopen(KanbanTask task)
            {
                var result = _broker.ReopenConversationTask(task.Id, _identity, _project.Id, task.UpdatedAt);
                if (result.Success)
                {
                    _session.FollowUpNeedsSignOff = true;
                    _dirty = true;
                }
                return result;
            }

            // Connect and validate first. Change a Done card only when a work message is ready for dispatch.
            bool reopenOnDispatch = !preparing && (!_userRequestedCompaction || startingGoal);
            bool taskReady = EnsureTaskReadyForExecution(_session.TaskId, _identity, _project.Id,
                _broker.GetTask, () => _broker.ClaimTask(_session.TaskId, _identity,
                    allowReassign: false, expectedProjectId: _project.Id),
                allowCompleted: true, reopen: reopenOnDispatch ? Reopen : null, allowConversationOnly: allowConversationOnly,
                reserve: () => _store.EnsureTaskOwnership(_ownership, ProjectId, _session.TaskId));
            if (!taskReady && allowConversationOnly && !string.IsNullOrEmpty(_session.TaskId))
                _store.ReleaseTaskOwnership(_ownership, ProjectId, _session.TaskId);
            return taskReady;
        }

        // Shared by both providers. A queued claim is durable ownership, but is not permission
        // to execute yet. Recheck after asynchronous startup without reactivating paused work.
        internal static bool EnsureTaskReadyForExecution(string taskId, string identity, string projectId,
            Func<string, KanbanTask> getTask, Func<ClaimTaskResult> claim,
            bool allowCompleted = false, Func<KanbanTask, SetTaskActiveResult> reopen = null, bool allowConversationOnly = false,
            Action reserve = null)
        {
            if (string.IsNullOrEmpty(taskId)) return false;
            if (string.IsNullOrWhiteSpace(identity) || string.IsNullOrWhiteSpace(projectId))
                throw new InvalidOperationException("Task execution requires a registered identity and project.");
            var task = getTask(taskId);
            if (task == null || !string.Equals(task.ProjectId, projectId, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The assigned task is missing or belongs to another project.");
            if (allowCompleted && task.Status == "done" && !task.IsQuickTask &&
                string.Equals(task.Assignee, identity, StringComparison.OrdinalIgnoreCase))
            {
                reserve?.Invoke();
                if (reopen == null) return true;
                var result = reopen(task);
                if (!result.Success) throw new InvalidOperationException(result.Error);
                task = getTask(taskId);
            }
            else if (task.Status == "todo")
            {
                if (allowConversationOnly) return false;
                var claimed = claim();
                if (claimed?.Success != true)
                    throw new InvalidOperationException(claimed?.Error ?? "The task could not be claimed.");
                task = getTask(taskId);
            }
            if (task == null || !string.Equals(task.ProjectId, projectId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(task.Assignee, identity, StringComparison.OrdinalIgnoreCase)
                || task.Status != "in_progress" || task.SubStatus != "active")
            {
                if (allowConversationOnly) return false;
                throw new InvalidOperationException("The assigned task must be active and owned by this conversation before work can start. Queued or paused work must be activated first.");
            }
            reserve?.Invoke();
            return true;
        }

        private void HandleNotification(string method, JsonElement data)
        {
            string eventThread = String(data, "threadId");
            if (eventThread != null && eventThread != _session.ThreadId && method != "thread/tokenUsage/updated" && method != "thread/started" && method != "serverRequest/resolved")
            {
                if (_helpers.ContainsKey(eventThread))
                    Post("helperEvent", new { id = eventThread, method, data, receivedUtc = DateTime.UtcNow }, helperId: eventThread);
                if (_helpers.ContainsKey(eventThread) && method == "thread/status/changed" &&
                    data.TryGetProperty("status", out var helperStatus))
                    HandleNativeHelperStatus(eventThread, helperStatus);
                // Child messages belong in their own transcript, never in the lead's response.
                if (_helpers.ContainsKey(eventThread) && (method == "turn/started" || method == "turn/completed"))
                {
                    if (method == "turn/started") ObserveHelperActivity(eventThread);
                    string childStatus = method == "turn/completed" && data.TryGetProperty("turn", out var childTurn) ? String(childTurn, "status", "completed") : "running";
                    SetHelperStatus(eventThread, childStatus == "interrupted" ? "stopped" : childStatus == "failed" ? "failed" : childStatus, childStatus);
                    if (!_working) SetStatus(_stopRequested ? (HelpersActive ? "Stopping helpers" : "Stopped") : HelpersActive ? "Helpers running" : "Ready"); else PublishTeam();
                }
                return;
            }
            if (method == "thread/started" && data.TryGetProperty("thread", out var child) && _session.ThreadId != null && String(child, "parentThreadId") == _session.ThreadId)
            {
                string childId = String(child, "id");
                if (childId != null)
                {
                    var role = _agentRoles.FirstOrDefault(profile => profile.Name == String(child, "agentRole"));
                    _helpers.TryGetValue(childId, out var previous);
                    _helpers[childId] = MergeHelperMetadata(previous, new { id = childId,
                        name = String(child, "agentNickname") ?? String(previous, "name") ?? role?.DisplayName ?? "Helper",
                        role = role?.Role ?? String(child, "agentRole") ?? String(previous, "role") ?? "Native worker",
                        profileName = role?.DisplayName, profileId = role?.ProfileId,
                        model = String(child, "model") ?? String(previous, "model") ?? role?.Model,
                        effort = String(child, "reasoningEffort") ?? String(previous, "effort") ?? role?.Effort,
                        modelSource = String(child, "model") != null ? "Runtime" : String(previous, "modelSource") ?? "Profile", status = String(previous, "status", "submitted") });
                    if (Guid.TryParseExact(childId, "D", out _))
                    {
                        try
                        {
                            _broker.TaskDb.SaveNativeSessionIfAbsent(new SessionLineageRecord
                            {
                                SessionId = childId, ParentSessionId = _session.ThreadId,
                                AgentName = String(child, "agentNickname") ?? String(child, "agentRole") ?? "Codex descendant",
                                SessionType = "codex-descendant", ProjectPath = _session.WorkingDirectory
                            });
                        }
                        catch (Exception error) { Trace.TraceError("Native lineage registration failed: {0}", error.GetType().Name); }
                    }
                    _session.Helpers = new Dictionary<string, JsonElement>(_helpers);
                    _dirty = true;
                    PublishTeam();
                }
            }
            else if (method == "thread/status/changed" && data.TryGetProperty("status", out var leadStatus))
            {
                _leadNativeStatus = String(leadStatus, "type");
                _leadNativeWait = null;
                if (leadStatus.TryGetProperty("activeFlags", out var nativeFlags) && nativeFlags.ValueKind == JsonValueKind.Array)
                {
                    var values = nativeFlags.EnumerateArray().Where(flag => flag.ValueKind == JsonValueKind.String).Select(flag => flag.GetString()).ToArray();
                    if (values.Contains("waitingOnUserInput")) _leadNativeWait = "Waiting for user input";
                    else if (values.Contains("waitingOnApproval")) _leadNativeWait = "Waiting for approval";
                }
                MonitoringChanged?.Invoke();
                if (_leadNativeStatus == "active" && leadStatus.TryGetProperty("activeFlags", out var flags) &&
                    flags.ValueKind == JsonValueKind.Array && flags.GetArrayLength() > 0 &&
                    _session.CompactionContinuation?.State == "observed")
                {
                    _session.CompactionContinuation.State = "waiting-for-user";
                    _dirty = true;
                }
                if (_leadNativeStatus == "idle") _ = ContinueAfterCompactionAsync();
                SettleFinishedTurnTasks();
                PublishFeedbackIfIdle();
            }
            else if (method is "thread/goal/updated" or "thread/goal/cleared")
            {
                if (eventThread == _session.ThreadId && eventThread != null)
                {
                    _goalNotificationVersion++;
                    var goal = method == "thread/goal/cleared" ? null : ConversationGoal.Read(data, eventThread);
                    UpdateConversationGoal(goal);
                }
            }
            else if (method == "thread/tokenUsage/updated" && data.TryGetProperty("tokenUsage", out var usage))
            {
                string threadId = String(data, "threadId");
                if (threadId == _session.ThreadId || (threadId != null && _helpers.ContainsKey(threadId)))
                {
                    if (_session.TokenUsage.TryGetValue(threadId, out var reported) && JsonElement.DeepEquals(usage, reported))
                        return;
                    _session.TokenUsage[threadId] = usage.Clone();
                    _dirty = true;
                    PublishUsage();
                }
            }
            else if (method == "account/rateLimits/updated" && data.TryGetProperty("rateLimits", out var limits))
            {
                CodexRateLimits.Update(limits);
            }
            else if (method == "item/agentMessage/delta")
            {
                var message = Assistant(String(data, "itemId", "response"));
                message.Text += String(data, "delta", "");
                _dirty = true;
                QueueStreamMessage(message);
            }
            else if (method == "item/commandExecution/outputDelta") Post("leadEvent", new { method, data });
            else if (method == "item/reasoning/summaryTextDelta" || method == "item/plan/delta")
                Post("leadProgress", new { id = String(data, "itemId", "progress"), kind = method == "item/plan/delta" ? "Plan" : "Reasoning summary", delta = String(data, "delta", "") });
            else if ((method == "item/started" || method == "item/completed") && data.TryGetProperty("item", out var item))
            {
                ObserveCompactionItem(method, data, item);
                string type = String(item, "type", "activity");
                string id = String(item, "id", Guid.NewGuid().ToString("N"));
                if (type == "collabAgentToolCall" && String(item, "tool") == "wait")
                {
                    _waitingForAgent = method == "item/started";
                    MonitoringChanged?.Invoke();
                }
                if (type == "reasoning" && item.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Array)
                {
                    string safeSummary = string.Join("\n", summary.EnumerateArray().Select(part => part.ValueKind == JsonValueKind.String ? part.GetString() : String(part, "text", "")));
                    if (!string.IsNullOrWhiteSpace(safeSummary)) Post("leadProgress", new { id, kind = "Reasoning summary", text = safeSummary, replace = true });
                }
                else if (type == "agentMessage" && item.TryGetProperty("text", out var text))
                {
                    var message = Assistant(id);
                    message.Text = text.GetString() ?? "";
                    if (method == "item/completed" && _session.Provider == "codex" && String(data, "threadId") == _session.ThreadId)
                        _feedbackHandoff.Observe(String(data, "turnId"), message, String(item, "phase"));
                    QueueStreamMessage(message);
                    _dirty = true;
                }
                else if (type != "agentMessage" && type != "userMessage" && type != "reasoning")
                {
                    string nativeTool = String(item, "tool");
                    bool nativeMessage = type == "collabAgentToolCall" &&
                        new[] { "sendMessage", "sendInput", "followupTask" }.Contains(nativeTool);
                    string activityStatus = nativeMessage ? NativeMessageStatus(String(item, "status"))
                        : type == "antigravityToolCall" ? String(item, "status", "working")
                        : method == "item/started" ? "working" : String(item, "status", "completed");
                    var activity = new { id, kind = type, title = String(item, "command") ?? nativeTool ?? String(item, "name") ?? type,
                        status = activityStatus, detail = item.Clone() };
                    var activityRecord = JsonSerializer.SerializeToElement(activity);
                    if (_savedActivityIndices.TryGetValue(id, out int existingActivity))
                        _session.Activities[existingActivity] = activityRecord;
                    else
                    {
                        _savedActivityIndices[id] = _session.Activities.Count;
                        _session.Activities.Add(activityRecord);
                    }
                    _dirty = true;
                    Post("activity", activity);
                    if (type == "collabAgentToolCall") CaptureHelpers(item, method == "item/completed");
                    if (type == "subAgentActivity") CaptureNativeHelper(item);
                }
            }
            else if (method == "model/rerouted" && eventThread == _session.ThreadId &&
                String(data, "turnId") is string reroutedTurn && reroutedTurn == _turnId)
            {
                _desktopReroutedTurn = reroutedTurn;
                _desktopReroutedModel = String(data, "toModel");
            }
            else if (method == "turn/started" && data.TryGetProperty("turn", out var started))
            {
                _finishedTurnSucceeded = null;
                _leadTurnCompleted = false;
                _leadNativeStatus = null;
                _turnId = String(started, "id");
                if (_session.Delegation?.State == "running") _delegatedTurnId = _turnId;
                if (String(data, "threadId", _session.ThreadId) == _session.ThreadId)
                {
                    _feedbackHandoff.Start(_turnId);
                    if (_nativeCommandPanelOpen && _turnId != null) _ = VerifyNativeMenuTurnAsync(_turnId);
                    if (_userRequestedCompaction) _ownedTurnId = _turnId;
                    _working = true;
                    SetStatus("Working");
                }
            }
            else if (method == "turn/completed")
            {
                bool wasWorking = _working;
                FlushStreamMessages();
                _leadTurnCompleted = true;
                _waitingForAgent = false;
                _working = false;
                _turnId = null;
                foreach (string card in _approvals.Where(pair => pair.Value.Method != UserQuestionRequest &&
                    !_helpers.ContainsKey(String(pair.Value.Parameters, "threadId", ""))).Select(pair => pair.Key).ToArray())
                {
                    _approvals.Remove(card);
                    Post("approvalResolved", new { id = card });
                }
                string status = data.TryGetProperty("turn", out var turn) ? String(turn, "status", "unknown") : "unknown";
                if (_session.Provider == "codex") RecordDesktopTurnCompletion(String(turn, "id"), status);
                if (_session.Delegation != null && status != "completed")
                    _managedDelegationStopReason = status;
                if (data.TryGetProperty("turn", out var completed) && completed.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
                {
                    if (_session.Delegation != null)
                        _managedDelegationStopReason = String(error, "message", status);
                    Post("error", new { message = String(error, "message", "The turn could not complete.") });
                }
                _dirty = true;
                SaveIfDirty();
                // A plain conversation can report a ready response. Board notifications follow persisted status.
                if (!_nativeDiscoveryRunning && _session.Provider == "codex") _ = RefreshNativeUsageAsync(includeUsage: false);
                if (wasWorking && !_stopRequested && !_userRequestedCompaction &&
                    string.IsNullOrEmpty(_session.TaskId) && status == "completed")
                    _pendingCompletion = ("Response ready", _session.Title);
                SetStatus(_stopRequested ? (HelpersActive ? "Lead stopped; helpers still active" : "Stopped") : status == "completed" ? (HelpersActive ? "Helpers running" : "Ready") : status);
                if (_approvals.Count == 0) Post("approvalsCleared", new { });
                if (_session.AutoCheckpoint) _ = SaveLocalCheckpointAsync();
                ObserveCompactionTurnEnd(data, status);
                _feedbackHandoff.Complete(String(turn, "id"), wasWorking && status == "completed" && !_stopRequested && !_userRequestedCompaction);
                PublishFeedbackIfIdle();
                if (wasWorking && !_working && !_userRequestedCompaction && _identity != null &&
                    _session.CompactionContinuation?.State != "waiting-for-idle")
                {
                    _finishedTurnSucceeded = status == "completed" && !_stopRequested;
                    SettleFinishedTurnTasks();
                }
                ScheduleCompletedGoalClear();
            }
            else if (method == "serverRequest/resolved")
            {
                if (data.TryGetProperty("requestId", out var requestId))
                {
                    string card = _approvals.FirstOrDefault(pair => pair.Value.Id.GetRawText() == requestId.GetRawText()).Key;
                    if (card != null)
                    {
                        var resolved = _approvals[card];
                        _approvals.Remove(card);
                        _questionResponsesSent.Remove(card);
                        ClearResolvedAttention(resolved.Parameters);
                        Post("approvalResolved", new { id = card });
                        SetStatus(_approvals.Values.Any(approval => approval.Method == UserQuestionRequest) ? "Waiting for your answer" :
                            _approvals.Count > 0 ? "Waiting for permission" : _working ? "Working" : HelpersActive ? "Helpers running" : "Ready");
                    }
                }
            }
        }

        private void CaptureHelpers(JsonElement item, bool completed)
        {
            if (String(item, "senderThreadId") != _session.ThreadId) return;
            string tool = String(item, "tool");
            if (item.TryGetProperty("receiverThreadIds", out var receivers))
                foreach (var receiver in receivers.EnumerateArray())
                {
                    string id = receiver.GetString();
                    if (string.IsNullOrWhiteSpace(id)) continue;
                    if (!_helpers.ContainsKey(id) && tool != "spawnAgent") continue;
                    if (!_helpers.ContainsKey(id))
                    {
                        _helpers[id] = JsonSerializer.SerializeToElement(new { id, name = "Helper " + id.Substring(0, Math.Min(8, id.Length)), role = "Native Codex worker", assignment = String(item, "prompt"), model = String(item, "model"), effort = String(item, "reasoningEffort"), status = "submitted" });
                        _ = RefreshHelperMetadataAsync(id);
                    }
                    else if ((tool == "spawnAgent" || tool == "followupTask") && String(item, "prompt") is string assignment)
                    {
                        _helpers[id] = MergeHelperMetadata(_helpers[id], new { assignment });
                    }
                    if (tool == "closeAgent" && String(item, "status") == "completed")
                    {
                        _helpers[id] = MergeHelperMetadata(_helpers[id], new { status = "shutdown" });
                        if (_monitors.TryGetValue(id, out var monitor) && !monitor.IsDisposed) monitor.Close();
                        Post("helperViewClosed", new { id });
                    }
                    if (completed && String(item, "status") == "completed" && tool is "followupTask" or "sendInput")
                    {
                        ReopenHelperView(id);
                        ObserveHelperActivity(id);
                    }
                    if (completed && String(item, "status") == "completed" && receivers.GetArrayLength() == 1 &&
                        (tool == "spawnAgent" || tool == "followupTask"))
                    {
                        var binding = ReadNativeAssignment(id, String(item, "prompt"));
                        if (binding != null)
                        {
                            _pendingHelperBindings[id] = binding;
                            ConfirmNativeAssignment(id);
                        }
                    }
                }
            if (item.TryGetProperty("agentsStates", out var states) || item.TryGetProperty("agentStates", out states))
                foreach (var helper in states.EnumerateObject())
                {
                    if (!_helpers.ContainsKey(helper.Name) && tool != "spawnAgent") continue;
                    _helpers.TryGetValue(helper.Name, out var previous);
                    string status = tool == "closeAgent" && String(item, "status") == "completed" &&
                        receivers.ValueKind == JsonValueKind.Array && receivers.EnumerateArray().Any(receiver =>
                            receiver.ValueKind == JsonValueKind.String && receiver.GetString() == helper.Name)
                        ? "shutdown" : String(helper.Value, "status", String(previous, "status", "unknown"));
                    _helpers[helper.Name] = MergeHelperMetadata(previous, new { id = helper.Name, name = String(previous, "name", "Helper " + helper.Name.Substring(0, Math.Min(8, helper.Name.Length))), role = String(previous, "role", "Native Codex worker"), status });
                    ObserveHelperViewStatus(helper.Name, status);
                }
            _session.Helpers = new Dictionary<string, JsonElement>(_helpers);
            _dirty = true;
            PublishTeam();
        }

        internal static string NativeMessageStatus(string status)
        {
            // Collab item completion reports the tool outcome, not a recipient receipt.
            return status switch
            {
                "inProgress" => "submitted",
                "completed" => "submitted; acknowledgement unknown",
                "failed" => "failed",
                _ => "delivery unknown"
            };
        }

        private void CaptureNativeHelper(JsonElement item)
        {
            string id = String(item, "agentThreadId");
            if (id == null) return;
            _helpers.TryGetValue(id, out var previous);
            string kind = String(item, "kind", "running");
            string model = String(item, "model") ?? String(previous, "model");
            _helpers[id] = MergeHelperMetadata(previous, new { id, name = String(item, "agentPath") ?? String(previous, "name", "Helper"), role = String(previous, "role", "Native specialist"),
                profileName = String(previous, "profileName"), profileId = String(previous, "profileId"), model, effort = String(item, "reasoningEffort") ?? String(previous, "effort"),
                modelSource = String(item, "model") != null ? "Runtime" : String(previous, "modelSource"),
                status = kind == "started" ? "running" : kind,
                turnStatus = kind == "completed" ? "completed" : kind == "started" ? "running" : null });
            _session.Helpers = new Dictionary<string, JsonElement>(_helpers);
            _dirty = true;
            ObserveHelperViewStatus(id, String(_helpers[id], "status"));
            _ = RefreshHelperMetadataAsync(id);
            if (!_working) SetStatus(_stopRequested ? (HelpersActive ? "Stopping helpers" : "Stopped") : HelpersActive ? "Helpers running" : "Ready"); else PublishTeam();
        }

        // Native lifecycle notifications are partial snapshots. Retain the saved
        // assignment and recovery information when a later event omits them.
        internal static JsonElement MergeHelperMetadata(JsonElement previous, object changes)
        {
            var fields = previous.ValueKind == JsonValueKind.Object
                ? previous.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone())
                : new Dictionary<string, JsonElement>();
            foreach (var field in JsonSerializer.SerializeToElement(changes).EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.Null)
                    fields[field.Name] = field.Value.Clone();
            }
            return JsonSerializer.SerializeToElement(fields);
        }

        private void SetHelperStatus(string id, string status, string turnStatus = null)
        {
            if (!_helpers.TryGetValue(id, out var helper)) return;
            var fields = helper.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone());
            fields["status"] = JsonSerializer.SerializeToElement(status);
            if (turnStatus != null) fields["turnStatus"] = JsonSerializer.SerializeToElement(turnStatus);
            _helpers[id] = JsonSerializer.SerializeToElement(fields);
            _session.Helpers = new Dictionary<string, JsonElement>(_helpers);
            _dirty = true;
            ObserveHelperViewStatus(id, status);
        }

        internal static bool HelperIsHistorical(string boardStatus, bool scopedTaskKnown, bool legacyCompleted)
        {
            if (scopedTaskKnown) return boardStatus == "done";
            return legacyCompleted;
        }

        internal static bool HelperWasClosed(string status, string previousStatus) =>
            status == "shutdown" || status == "closed" ||
            ((status == "disconnected" || status == "handoff required") &&
                (previousStatus == "shutdown" || previousStatus == "closed"));

        internal static bool HelperHasFinishedResponse(string status, string previousStatus, string turnStatus) =>
            status == "completed" || ((status is "idle" or "not loaded" or "disconnected" or "handoff required") &&
                (turnStatus == "completed" || (string.IsNullOrEmpty(turnStatus) && previousStatus == "completed")) &&
                previousStatus != "submitted" && !HelperHasActiveExecution(previousStatus));

        private async Task RefreshHelperMetadataAsync(string id)
        {
            if (_codex == null) return;
            try
            {
                bool legacyCompleted = _helpers.TryGetValue(id, out var savedHelper) &&
                    HelperHasFinishedResponse(String(savedHelper, "status"), String(savedHelper, "previousStatus"), String(savedHelper, "turnStatus"));
                bool closed = HelperWasClosed(String(savedHelper, "status"), String(savedHelper, "previousStatus"));
                var linkedTask = _session.HelperTaskIds != null && _session.HelperTaskIds.TryGetValue(id, out var taskId)
                    ? _broker.GetTask(taskId) : null;
                bool scopedTaskKnown = linkedTask != null && string.Equals(linkedTask.ProjectId, _project.Id, StringComparison.OrdinalIgnoreCase);
                bool completed = HelperIsHistorical(linkedTask?.Status, scopedTaskKnown, legacyCompleted);
                if (string.IsNullOrWhiteSpace(_session.ThreadId)) throw new InvalidOperationException("The original parent thread is unavailable.");
                var thread = await _codex.RecoverHelperThreadAsync(id, resumeIfNotLoaded: !completed && !closed && !HelperViewIsClosed(savedHelper), expectedRootId: _session.ThreadId);
                OnUi(() =>
                {
                    if (!_helpers.TryGetValue(id, out var previous)) return;
                    _verifiedHelperIds.Add(id);
                    ConfirmNativeAssignment(id);
                    string agentType = String(thread, "agentRole");
                    var profile = _agentRoles.FirstOrDefault(role => role.Name == agentType);
                    string status = closed ? "shutdown" : completed ? "completed" : String(previous, "status", "unknown");
                    if (thread.TryGetProperty("status", out var threadStatus))
                    {
                        string nativeStatus = String(threadStatus, "type");
                        if (nativeStatus == "active") status = "running";
                        else if (nativeStatus == "idle" && status != "completed") status = "idle";
                        else if (nativeStatus == "systemError") status = "error";
                        else if (nativeStatus == "notLoaded" && new[] { "running", "working", "pendingInit", "started" }.Contains(status)) status = "not loaded";
                    }
                    _helpers[id] = MergeHelperMetadata(previous, new { id, name = String(thread, "agentNickname") ?? String(previous, "name"), role = profile?.Role ?? agentType ?? String(previous, "role"), profileName = profile?.DisplayName ?? String(previous, "profileName"), profileId = profile?.ProfileId ?? String(previous, "profileId"),
                        assignment = String(previous, "assignment"), model = String(thread, "model") ?? String(previous, "model") ?? profile?.Model,
                        effort = String(thread, "reasoningEffort") ?? String(previous, "effort") ?? profile?.Effort, modelSource = String(thread, "model") != null ? "Runtime" : String(previous, "modelSource", profile == null ? "Requested" : "Profile"), status, turnStatus = String(previous, "turnStatus") });
                    _session.Helpers = new Dictionary<string, JsonElement>(_helpers);
                    _dirty = true;
                    ObserveHelperViewStatus(id, status);
                    if (!_working) SetStatus(_stopRequested ? (HelpersActive ? "Stopping helpers" : "Stopped") : HelpersActive ? "Helpers running" : "Ready"); else PublishTeam();
                });
            }
            catch (Exception error) when (error is InvalidOperationException || error is IOException || error is OperationCanceledException || error is TimeoutException || error is KeyNotFoundException)
            {
                OnUi(() =>
                {
                    if (!_helpers.TryGetValue(id, out var previous)) return;
                    _verifiedHelperIds.Remove(id);
                    var fields = previous.EnumerateObject().ToDictionary(field => field.Name, field => field.Value.Clone());
                    fields["status"] = JsonSerializer.SerializeToElement("handoff required");
                    string reason = error.Message ?? "Native helper recovery was unavailable.";
                    fields["recoveryError"] = JsonSerializer.SerializeToElement(reason.Substring(0, Math.Min(reason.Length, 300)));
                    _helpers[id] = JsonSerializer.SerializeToElement(fields);
                    _session.Helpers = new Dictionary<string, JsonElement>(_helpers);
                    _dirty = true;
                    PublishTeam();
                });
            }
        }

        private void PublishTeam(HelperMonitorDocument monitor = null)
        {
            var profile = string.IsNullOrEmpty(_session.ProfileId) ? null : _broker.GetProfile(_session.ProfileId)?.Profile;
            Post("team", new { lead = new { name = profile?.DisplayName ?? _session.ProfileId ?? "Conversation lead", role = profile?.Role ?? "Conversation agent", model = _session.Model, effort = _session.Effort, status = _status, executing = _working && _turnId != null }, helpers = _helpers.Values.Cast<object>().Concat(WorkspaceRoster()) }, monitor);
            if (monitor != null) return;
            UpdateTabTitle();
            SettleFinishedTurnTasks();
            PublishFeedbackIfIdle();
            PublishCompletionIfIdle();
            ScheduleManagedLeadWake();
            MonitoringChanged?.Invoke();
        }

        private void SettleFinishedTurnTasks()
        {
            // A lead response can arrive while a helper or a user request is still active.
            if (_finishedTurnSucceeded is not bool completed || _identity == null || IsWorking || _leadNativeWait != null ||
                _goalCommandRunning || _conversationGoal?.Status == "active" ||
                _helpers.Values.Any(helper => String(helper, "status") == "submitted"))
                return;

            _finishedTurnSucceeded = null;
            var reopenedTaskId = _session.FollowUpNeedsSignOff ? _session.TaskId : null;
            foreach (string error in _broker.SettleConversationTasks(_project.Id, _identity,
                completed && (_conversationGoal == null || _conversationGoal.Status == "complete"), reopenedTaskId))
                Post("error", new { message = "Could not settle task: " + error });
            FinishManagedDelegation(completed && (_conversationGoal == null || _conversationGoal.Status == "complete"),
                completed ? null : _managedDelegationStopReason ?? "The provider turn ended without a successful result.");
        }

        private void PublishUsage(HelperMonitorDocument monitor = null)
        {
            var native = _nativeUsage;
            Post("usage", new
            {
                rootThreadId = _session.ThreadId, nativeLoading = _nativeUsageLoading, nativeError = _nativeUsageError,
                claude = _session.Provider == "claude" ? _session.ClaudeUsage?.TakeLast(20).Reverse().ToArray() : null,
                accountLimits = _session.Provider == "codex" ? CodexRateLimits.Current() : null,
                accountStatus = _session.Provider == "codex" ? CodexRateLimits.ReadStatus : null,
                threads = _session.TokenUsage.Select(pair => new
                {
                    id = pair.Key, name = pair.Key == _session.ThreadId ? "This conversation" :
                        (_helpers.TryGetValue(pair.Key, out var helper) ? String(helper, "name", "Helper") : "Helper"),
                    model = pair.Key == _session.ThreadId ? _session.Model :
                        (_helpers.TryGetValue(pair.Key, out var modelHelper) ? String(modelHelper, "model") : null),
                    effort = pair.Key == _session.ThreadId ? _session.Effort :
                        (_helpers.TryGetValue(pair.Key, out var effortHelper) ? String(effortHelper, "effort") : null), usage = pair.Value
                }),
                native = native == null ? null : new
                {
                    rootFound = native.RootFound, unreadable = native.UnreadableFiles, project = _project.Name,
                    threads = native.Threads.Select(row => new
                    {
                        id = row.Id, parent = row.Parent, kind = row.Kind, name = row.Name, model = row.Model, effort = row.Effort, tier = row.Tier,
                        input = row.Input, cached = row.Cached, output = row.Output, reasoning = row.Reasoning, responses = row.Responses,
                        inherited = row.Inherited, missingIds = row.MissingIds, invalidRecords = row.InvalidRecords, duplicates = row.Duplicates,
                        groups = row.Groups.Select(g => new { model = g.Model, effort = g.Effort, tier = g.Tier, input = g.Input, cached = g.Cached, output = g.Output, reasoning = g.Reasoning, responses = g.Responses }),
                        activity = row.Activity, assignment = UsageAssignment(row)
                    })
                }
            }, monitor);
        }

        private object UsageAssignment(NativeUsageReader.Row row)
        {
            string taskId = row.Kind == "conversation" ? _session.TaskId :
                _session.HelperTaskIds?.GetValueOrDefault(row.Id);
            if (string.IsNullOrEmpty(taskId)) return null;
            var task = _broker.GetTask(taskId);
            if (task == null || task.ProjectId != _project.Id) return null;
            return new { id = taskId, status = task.Status, created = task.CreatedAt, completed = task.CompletedAt };
        }

        private async Task RefreshNativeUsageAsync(bool includeUsage = true)
        {
            string id = _session.ThreadId;
            if (!Guid.TryParseExact(id, "D", out _) || (includeUsage && _nativeUsageLoading)) return;
            if (!includeUsage) _nativeDiscoveryRunning = true;
            else { _nativeUsageLoading = true; _nativeUsageError = false; PublishUsage(); }
            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                var folders = new[] { Path.Combine(home, ".codex", "sessions"), Path.Combine(home, ".codex", "archived_sessions") };
                var previous = _nativeUsage;
                var snapshot = await Task.Run(() => NativeUsageReader.Read(id, folders, includeUsage, previous));
                if (_disposing || !string.Equals(id, _session.ThreadId, StringComparison.OrdinalIgnoreCase)) return;
                foreach (var row in snapshot.Threads.Where(row => row.Kind != "conversation" && !ReferenceEquals(previous, snapshot)))
                {
                    string taskId = null;
                    _session.HelperTaskIds?.TryGetValue(row.Id, out taskId);
                    if (taskId != null && _broker.GetTask(taskId) == null) taskId = null;
                    _broker.TaskDb.SaveNativeSessionIfAbsent(new SessionLineageRecord
                    {
                        SessionId = row.Id, ParentSessionId = row.Parent, TaskId = taskId,
                        AgentName = row.Name, SessionType = "codex-" + row.Kind,
                        ProjectPath = _session.WorkingDirectory, StartedAt = row.Started
                    });
                }
                if (includeUsage) _nativeUsage = snapshot;
            }
            catch (Exception error) { if (includeUsage) _nativeUsageError = true; Trace.TraceError("Native usage discovery failed: {0}", error.GetType().Name); }
            finally { if (!includeUsage) _nativeDiscoveryRunning = false; else { _nativeUsageLoading = false; PublishUsage(); } }
        }

        private void OnRateLimitsChanged() => OnUi(() => PublishUsage());

        private async Task ReadHelperAsync(string id)
        {
            if (PublishWorkspaceSnapshot(id)) return;
            if (id == null || !_helpers.ContainsKey(id)) throw new InvalidOperationException("Choose a helper from this conversation.");
            try
            {
                await EnsureCodexConnectedAsync();
                if (string.IsNullOrWhiteSpace(_session.ThreadId)) throw new InvalidOperationException("The original parent thread is unavailable.");
                var verified = await _codex.RecoverHelperThreadAsync(id, resumeIfNotLoaded: false, expectedRootId: _session.ThreadId);
                var result = await _codex.RequestAsync("thread/read", new { threadId = id, includeTurns = true });
                var thread = result.GetProperty("thread");
                CodexConversationClient.ValidateHelperIdentity(thread, id);
                if (!verified.TryGetProperty("parentThreadId", out var oldParent) ||
                    !thread.TryGetProperty("parentThreadId", out var newParent) ||
                    oldParent.GetString() != newParent.GetString())
                    throw new InvalidOperationException("Native helper parent changed while reading its history.");
                Post("helper", new { id, name = String(thread, "agentNickname") ?? String(thread, "name") ?? "Helper", role = String(thread, "agentRole"), transcript = thread, updatedUtc = DateTime.UtcNow }, helperId: id);
                _ = RefreshHelperMetadataAsync(id);
            }
            catch (Exception error) when (error is InvalidOperationException || error is IOException || error is TimeoutException || error is OperationCanceledException)
            {
                Post("helperRead", new { id, error = error.Message, updatedUtc = DateTime.UtcNow }, helperId: id);
            }
        }

        private void HandleApproval(JsonElement id, string method, JsonElement parameters)
        {
            if (method == "item/commandExecution/requestApproval" || method == "item/fileChange/requestApproval" || method == "item/tool/requestUserInput" || method == "item/permissions/requestApproval")
            {
                string cardId = Guid.NewGuid().ToString("N");
                _approvals[cardId] = (id, method, parameters);
                Post("approval", new { id = cardId, kind = method, data = parameters });
                Post("helperAttention", new { id = String(parameters, "threadId"), requestId = cardId, status = "Waiting for approval or answer" });
                SetStatus(method == "item/tool/requestUserInput" ? "Waiting for your answer" : "Waiting for permission");
            }
            else if (method == "mcpServer/elicitation/request")
            {
                _ = _codex.RespondAsync(id, new { action = "cancel" });
                Post("error", new { message = "An MCP server requested additional sign-in or form input. Complete that server's setup before retrying." });
            }
            else
            {
                _ = _codex.RejectAsync(id, "This client does not support that request.");
                Post("error", new { message = "Codex requested an unsupported interaction: " + method });
            }
        }

        private async Task AnswerApprovalAsync(JsonElement request)
        {
            string cardId = String(request, "id", "");
            if (AnswerAntigravityApproval(cardId, String(request, "decision"))) return;
            if (_codex == null || !IsWorking || !_approvals.TryGetValue(cardId, out var approval)) throw new InvalidOperationException("That request is no longer active.");
            bool accept = String(request, "decision") == "accept";
            if (approval.Method == "item/tool/requestUserInput")
            {
                await AnswerQuestionAsync(request);
                return;
            }
            else if (approval.Method == "item/permissions/requestApproval")
            {
                object permissions = accept && approval.Parameters.TryGetProperty("permissions", out var requested) ? requested : new { };
                await _codex.RespondAsync(approval.Id, new { permissions, scope = "turn" });
            }
            else await _codex.RespondAsync(approval.Id, new { decision = accept ? "accept" : "decline" });
            _approvals.Remove(cardId);
            ClearResolvedAttention(approval.Parameters);
            Post("approvalResolved", new { id = cardId });
            SetStatus("Working");
        }

        private async Task StopAsync()
        {
            _projectShellCancellation?.Cancel();
            if (!IsWorking) return;
            _stopRequested = true;
            if (_session.CompactionContinuation != null &&
                new[] { "observed", "waiting-for-idle" }.Contains(_session.CompactionContinuation.State))
            {
                _session.CompactionContinuation.State = "interrupted";
                _dirty = true;
            }
            if (!_working)
            {
                SaveIfDirty();
                SetStatus(HelpersActive ? "Lead stopped; helpers still active" : "Stopped");
                return;
            }
            SetStatus("Stop requested - waiting for confirmation");
            _ = StopFallbackAsync();
            if (_session.Provider == TerminalKindHelper.LocalValue) _localTurn?.Cancel();
            else if (_session.Provider == TerminalKindHelper.ChatGptValue) StopChatGpt();
            else if (_session.Provider == AntigravityProvider) await StopAntigravityAsync();
            else if (_codex != null)
            {
                try { if (_turnId != null) await _codex.InterruptAsync(_session.ThreadId, _turnId); }
                catch (Exception error) { if (_codex != null) Post("error", new { message = "Lead stop not yet confirmed: " + error.Message }); }
            }
            else
            {
                _claude?.Dispose(); _claude = null;
                _verifiedHelperIds.Clear();
                _codex?.Dispose(); _codex = null; _threadReady = false;
                _working = false;
                if (_identity != null) _finishedTurnSucceeded = false;
                SetStatus("Stopped");
            }
        }

        private void ReleaseOwnership()
        {
            if (_ownership == null) return;
            foreach (var handle in _ownership) handle.Dispose();
            _ownership = null;
        }

        private void Fail(string error)
        {
            _pendingCompletion = null;
            _finishedTurnSucceeded = null;
            _working = false;
            foreach (string id in _helpers.Keys.ToArray())
                if (HelperHasActiveExecution(String(_helpers[id], "status"))) SetHelperStatus(id, "disconnected");
            _turnId = null;
            _approvals.Clear();
            _questionResponsesSent.Clear();
            _verifiedHelperIds.Clear();
            _pendingHelperBindings.Clear();
            DisconnectAntigravity();
            _codex?.Dispose(); _codex = null; _threadReady = false;
            FinishManagedDelegation(false, error);
            _dirty = true;
            SaveIfDirty();
            ReleaseOwnership();
            Post("approvalsCleared", new { });
            Post("error", new { message = error });
            SetStatus("Needs attention");
        }

        private void SetStatus(string status)
        {
            // Connection, steering and input waits belong to the same lead turn.
            if (_working && !_leadElapsed.IsRunning) _leadElapsed.Restart();
            else if (!_working) _leadElapsed.Stop();

            _status = status;
            Post("status", new
            {
                working = IsWorking,
                leadWorking = _working,
                leadElapsedMs = _leadElapsed.ElapsedMilliseconds,
                stopping = _stopRequested && IsWorking,
                canSteer = CanSteerLead,
                text = status
            });
            PublishTeam();
        }
        private void SaveIfDirty()
        {
            if (!_dirty) return;
            if (_ownership == null && File.Exists(Path.Combine(_store.Root, _session.Id + ".json"))) return;
            try { _store.Save(_session, indexHistory: !_working); _dirty = false; }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException) { Post("error", new { message = "Could not save conversation history: " + error.Message }); }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _projectShellCancellation?.Cancel();
            if (disposing && !_disposing)
            {
                _disposing = true;
                _broker.TasksUpdated -= OnBoardTasksUpdated;
                CodexRateLimits.Changed -= OnRateLimitsChanged;
                _localTurn?.Cancel();
                _localClient.Dispose();
                _helperIdleTimer.Stop(); _helperIdleTimer.Dispose();
                _saveTimer.Stop(); _saveTimer.Dispose();
                _streamTimer.Stop(); _streamTimer.Dispose();
                _tabMenu?.Dispose();
                foreach (var worker in _workspaceWorkers.Values) worker.WorkspaceOutput -= RelayWorkspaceWorker;
                _workspaceWorkers.Clear();
                _artifactLinkMenu?.Dispose();
                ReleaseDictation();
                _attachmentImport?.Cancel();
                CancelAttachmentUpload();
                foreach (var monitor in _monitors.Values.ToArray()) monitor.Dispose();
                _monitors.Clear();
                _codex?.Dispose(); _claude?.Dispose(); DisconnectAntigravity(); StopChatGpt();
                if (_registeredTerminalId != null) _broker.UnregisterTerminal(_registeredTerminalId);
                SaveIfDirty();
                ReleaseOwnership();
                RemoveTaskDropTarget();
                _webView.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}

