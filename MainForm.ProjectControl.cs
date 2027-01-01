using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Services;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal
{
    public partial class MainForm
    {
        private readonly ProjectOpenGate _projectOpenLaunches = new();
        private bool _projectControlReady;
        private bool _externalMessagePending;
        private NotifyIcon _completionTrayIcon;
        private ConversationDocument _lastCompletionPane;

        private void ResolveConversationLock(ConversationDocument requested)
        {
            var blockers = OpenProjectPanes().Where(pane => pane.BlocksConversation(requested)).ToArray();
            if (blockers.Length == 0)
            {
                ShowExternalConversationLock(requested);
                return;
            }

            var cancel = TaskDialogButton.Cancel;
            var page = new TaskDialogPage
            {
                Caption = "Resolve conversation lock", Heading = "Another tab holds this conversation or task",
                Text = "Choose a tab to inspect it. You can also close an idle tab and release its lock.",
                DefaultButton = cancel
            };
            var actions = new Dictionary<TaskDialogButton, (ConversationDocument Pane, bool Close)>();
            foreach (var blocker in blockers)
            {
                string label = $"{blocker.ExternalProjectName} · {blocker.Text}";
                var focus = new TaskDialogCommandLinkButton($"Go to {label}");
                actions.Add(focus, (blocker, false));
                page.Buttons.Add(focus);
                if (blocker.CanCloseWithoutInterrupting)
                {
                    var close = new TaskDialogCommandLinkButton($"Close {label}");
                    actions.Add(close, (blocker, true));
                    page.Buttons.Add(close);
                }
            }
            page.Buttons.Add(cancel);
            var result = TaskDialog.ShowDialog(this, page);
            if (!actions.TryGetValue(result, out var action) || action.Pane.IsDisposed) return;
            if (!action.Close)
            {
                BringConversationForward(action.Pane);
                return;
            }
            if (!action.Pane.BlocksConversation(requested)) return;
            if (!action.Pane.CloseIdleBlocker())
            {
                MessageBox.Show(this, "The blocking tab could not close while idle. Open it and check its work before retrying.",
                    "Resolve conversation lock", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (!requested.IsDisposed) BringConversationForward(requested);
        }

        private void ShowExternalConversationLock(ConversationDocument requested)
        {
            var close = TaskDialogButton.Close;
            var page = new TaskDialogPage
            {
                Caption = "Resolve conversation lock", Heading = "Check Codex Desktop or another Codex client",
                Text = "No matching tab is open in this MultiTerminal window. If another client holds the writer, continue there or let its active work finish and fully quit it before retrying here. In Codex Desktop, Ctrl+Q quits the app.",
                DefaultButton = close
            };
            var link = requested.CodexDesktopChatLink;
            var open = new TaskDialogCommandLinkButton("Open this chat in Codex Desktop");
            if (link != null) page.Buttons.Add(open);
            page.Buttons.Add(close);
            if (TaskDialog.ShowDialog(this, page) != open) return;

            try
            {
                // Use the registered Codex protocol to open the exact local chat.
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link.AbsoluteUri)
                {
                    UseShellExecute = true
                });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show(this, "Windows could not open the chat link. Open Codex Desktop and select the chat from its project history.",
                    "Open in Codex Desktop", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void EditConversationProjectSettings(string projectId)
        {
            if (_sharedProjectDatabase?.GetRichProject(projectId) == null) return;
            using var dialog = new Dialogs.EditProjectDialog(projectId, _sharedProjectDatabase, _currentTheme);
            if (dialog.ShowDialog(this) != DialogResult.OK) return;

            var updated = _sharedProjectDatabase.GetRichProject(projectId);
            if (updated != null)
            {
                if (_currentProject?.Id == projectId) _currentProject = updated;
                foreach (var pane in OpenProjectPanes(projectId)) pane.ApplyProjectName(updated.Name);
            }
            foreach (var terminal in _gridManager.GetTerminalDocuments())
                terminal.RefreshStartScreenProjects();
        }

        private void NotifyConversationCompleted(ConversationDocument pane, string heading, string subject)
        {
            if (_sessionSaveCompleted || IsDisposed || pane.IsDisposed) return;
            if (!ReferenceEquals(_dockPanel.ActiveDocument, pane) && _dockPanel.Theme is Docking.LiveDockTheme theme)
                theme.SetCompletion(pane, true);
            if (Terminal.NativeMethods.ForegroundBelongsToThisProcess() && pane.ContainsFocus) return;

            if (_completionTrayIcon == null)
            {
                _completionTrayIcon = new NotifyIcon { Icon = Icon ?? System.Drawing.SystemIcons.Application, Text = "MultiTerminal" };
                _completionTrayIcon.BalloonTipClicked += (_, _) =>
                {
                    if (_lastCompletionPane is { IsDisposed: false } completed && !_sessionSaveCompleted)
                        BringConversationForward(completed);
                };
            }
            _lastCompletionPane = pane;
            _completionTrayIcon.Visible = true;
            // Keep the notification concise and limit it to the project and conversation or task title.
            string text = string.IsNullOrWhiteSpace(subject) ? pane.ExternalProjectName : pane.ExternalProjectName + " · " + subject;
            _completionTrayIcon.ShowBalloonTip(5000, heading + " · MultiTerminal",
                text.Length <= 200 ? text : text.Substring(0, 197) + "...", ToolTipIcon.Info);
        }

        private void ConfigureProjectControl()
        {
            LoadingComplete += (_, _) => _projectControlReady = true;
            var control = _mcpServer.ProjectOpen;
            control.OnOpenRequested = id => DispatchProjectControlAsync(
                () => RequestProjectOpen(id),
                new ProjectOpenOutcome(ProjectOpenResult.Failed, id, Error: "MultiTerminal's window did not respond. Check open-state before retrying."));
            control.OnOpenStateRequested = () => DispatchProjectControlAsync(SnapshotOpenProjects, null);
            control.OnActivateRequested = (project, conversation, helper) => DispatchProjectControlAsync(
                () => ActivateConversation(project, conversation, helper),
                new ExternalConversationResult("unavailable", 503, Error: "MultiTerminal's window did not respond."));
            control.OnSendRequested = RequestExternalMessageAsync;
            control.OnDesktopCodexRequested = DispatchDesktopCodexAsync;
            control.RunProjectCommand = async (project, id, nonce, shell, script, request) =>
            {
                var run = await DispatchProjectControlAsync(() => DelegationPanes(project)
                    .FirstOrDefault(pane => pane.AuthenticatesDelegation(id, nonce))
                    ?.StartScopedProjectCommand(shell, script, request), (Task<ProjectShellResult>)null).ConfigureAwait(false);
                return run == null ? null : await run.ConfigureAwait(false);
            };
            control.OnDelegateRequested = (project, request, nonce) => DispatchProjectControlAsync(
                () => DispatchManagedDelegation(project, request, nonce), UnavailableDelegation);
            control.OnDelegationStatusRequested = (project, parent, child, nonce) => DispatchProjectControlAsync(
                () => ReadManagedDelegation(project, parent, child, nonce), UnavailableDelegation);
            control.OnDelegationHandled = (project, parent, child, nonce) => DispatchProjectControlAsync(
                () => ReadManagedDelegation(project, parent, child, nonce, handled: true), UnavailableDelegation);
            control.OnManagedUsageRequested = (project, parent, nonce, limit) => DispatchProjectControlAsync(
                () => EnumerateManagedUsage(project, parent, nonce, limit), (ManagedUsageEnumeration)null);
        }

        private async Task<T> DispatchProjectControlAsync<T>(Func<T> work, T unavailable)
        {
            if (IsDisposed || Disposing || !IsHandleCreated) return unavailable;
            var (ran, value) = await UiThreadCall.RunAsync(workItem => BeginInvoke(workItem),
                () => !_projectControlReady || _sessionSaveCompleted || _dockPanel == null || _dockPanel.IsDisposed ? unavailable : work(),
                UiThreadCall.DefaultTimeout).ConfigureAwait(false);
            return ran ? value : unavailable;
        }

        private IEnumerable<ConversationDocument> OpenProjectPanes(string projectId = null) =>
            _dockPanel.Contents.OfType<ConversationDocument>().Where(pane => !pane.IsDisposed &&
                (projectId == null || string.Equals(pane.ProjectId, projectId, StringComparison.Ordinal)));

        private ProjectOpenOutcome RequestProjectOpen(string id)
        {
            var project = _sharedProjectDatabase?.GetRichProject(id);
            if (project == null) return new(ProjectOpenResult.NotFound, id);

            var panes = OpenProjectPanes(project.Id).ToArray();
            var existing = panes.FirstOrDefault(pane => ReferenceEquals(_dockPanel.ActiveContent, pane))
                ?? panes.FirstOrDefault(pane => pane.IsWorking) ?? panes.FirstOrDefault();
            if (existing != null)
            {
                BringConversationForward(existing);
                return new(ProjectOpenResult.Focused, project.Id, project.Name, existing.Text,
                    existing.DockState == DockState.Float, panes.Length - 1);
            }

            if (_projectOpenLaunches.TryBegin(project.Id))
            {
                bool posted = false;
                try
                {
                    var sessions = new ConversationStore().ListMetadata(project.Id);
                    if (sessions.Count == 0)
                    {
                        ChooseProjectConversation(project, TerminalKindHelper.ParseOrDefault(project.DefaultTerminal), sessions);
                        StampLastOpenedBestEffort(project);
                        PresentProjectWindow();
                        return new(ProjectOpenResult.Opened, project.Id, project.Name);
                    }

                    // Release only after the normal session chooser finishes. Its modal loop can dispatch more REST calls.
                    BeginInvoke(new Action(() => CompleteProjectOpen(project.Id, sessions)));
                    posted = true;
                }
                finally
                {
                    if (!posted) _projectOpenLaunches.End(project.Id);
                }
            }
            return new(ProjectOpenResult.Launching, project.Id, project.Name);
        }

        private void CompleteProjectOpen(string id, List<ConversationSession> sessions)
        {
            try
            {
                if (_sessionSaveCompleted || IsDisposed || Disposing) return;
                var project = _sharedProjectDatabase.GetRichProject(id);
                if (project == null) return;
                var existing = OpenProjectPanes(id).FirstOrDefault();
                if (existing != null) { BringConversationForward(existing); return; }

                PresentProjectWindow();
                StampLastOpenedBestEffort(project);
                ChooseProjectConversation(project, TerminalKindHelper.ParseOrDefault(project.DefaultTerminal), sessions);
            }
            catch (Exception error)
            {
                _debugLogService?.Warning("Project control", $"Open failed for {id}: {error.Message}");
                if (!IsDisposed && !Disposing) MessageBox.Show(this, error.Message, "Open project");
            }
            finally { _projectOpenLaunches.End(id); }
        }

        private IReadOnlyList<ProjectOpenState> SnapshotOpenProjects() => OpenProjectPanes()
            .GroupBy(pane => pane.ProjectId, StringComparer.Ordinal).Select(group =>
            {
                var panes = group.Select(pane => pane.ExternalPaneInfo(_dockPanel.ActiveContent)).ToArray();
                return new ProjectOpenState(group.Key, panes.Length,
                    new(group.First().ExternalProjectName, panes.Any(pane => pane.Active),
                        _projectOpenLaunches.IsLaunching(group.Key), panes));
            }).ToArray();

        private ConversationDocument FindExternalConversation(string project, string conversation) => OpenProjectPanes(project)
            .FirstOrDefault(pane => string.Equals(pane.ConversationId, conversation, StringComparison.Ordinal));

        private void BringConversationForward(ConversationDocument pane)
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            if (pane.DockState == DockState.Float && pane.Pane?.FloatWindow is Form floating)
            {
                if (floating.WindowState == FormWindowState.Minimized) floating.WindowState = FormWindowState.Normal;
                floating.Activate();
            }
            pane.Activate();
            FlashIfInBackground();
        }

        private void PresentProjectWindow()
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            FlashIfInBackground();
        }

        private void FlashIfInBackground()
        {
            if (IsHandleCreated && !Terminal.NativeMethods.ForegroundBelongsToThisProcess())
                Terminal.NativeMethods.FlashTaskbarUntilForeground(Handle);
        }

        protected override void OnActivated(EventArgs e)
        {
            base.OnActivated(e);
            if (!IsHandleCreated || Control.MouseButtons != MouseButtons.None) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || _sessionSaveCompleted || Form.ActiveForm != this ||
                    _dockPanel?.ActiveDocument is not Docking.TerminalDocument terminal ||
                    terminal.IsDisposed || terminal.IsStartScreenVisible || terminal.TopLevelControl != this) return;

                // Restore input after Alt+Tab only when there is no other active control to preserve.
                Control focused = ActiveControl;
                while (focused is ContainerControl container && container.ActiveControl != null)
                    focused = container.ActiveControl;
                if (focused == null || focused is DockPanel or DockPane || focused == terminal ||
                    terminal.Terminal?.Contains(focused) == true)
                    terminal.FocusTerminal();
            }));
        }

        private ExternalConversationResult ActivateConversation(string project, string conversation, string helper)
        {
            var pane = FindExternalConversation(project, conversation);
            if (pane == null || (helper != null && !pane.HasExternalHelper(helper)))
                return new("not-found", 404, Error: "The requested conversation or helper is not open in this project.");
            BringConversationForward(pane);
            if (helper != null) pane.OpenHelperMonitor(helper);
            return new("focused", 200);
        }

        private async Task<ExternalConversationResult> RequestExternalMessageAsync(
            string project, string conversation, string text, CancellationToken cancellationToken)
        {
            var unavailable = new ExternalConversationResult("unavailable", 503, Error: "MultiTerminal's window did not respond.");
            var submission = await DispatchProjectControlAsync(
                () => ConfirmExternalMessageAsync(project, conversation, text, cancellationToken),
                Task.FromResult(unavailable)).ConfigureAwait(false);
            try { return await submission.WaitAsync(cancellationToken).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                return new("unconfirmed", 504, Error: "The request expired. Check the original conversation before attempting another submission.");
            }
        }

        private async Task<ExternalConversationResult> ConfirmExternalMessageAsync(
            string project, string conversation, string text, CancellationToken cancellationToken)
        {
            // Yield before the modal confirmation so the dispatch deadline covers posting, not the owner's decision.
            await Task.Yield();
            if (cancellationToken.IsCancellationRequested || _sessionSaveCompleted || IsDisposed || Disposing)
                return new("expired", 503);
            var pane = FindExternalConversation(project, conversation);
            if (pane == null) return new("not-found", 404, Error: "The requested conversation is not open in this project.");
            if (_externalMessagePending || !pane.CanAcceptExternalMessage)
                return new("unavailable", 409, Error: "Select an idle Codex conversation with an existing native thread.");
            if (CompactionEligibility.TryParseContextCommand(text.Trim(), out _))
                return new("invalid-message", 400, Error: "Submit context commands inside the conversation.");

            _externalMessagePending = true;
            try
            {
                BringConversationForward(pane);
                var decision = MessageBox.Show(this, $"Send this local application's message to the open conversation?\n\n{text}",
                    $"Send to {pane.ExternalProjectName}", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                if (decision != DialogResult.Yes) return new("declined", 403);
                if (cancellationToken.IsCancellationRequested) return new("expired", 504);
                if (_sessionSaveCompleted || pane.IsDisposed || !pane.CanAcceptExternalMessage)
                    return new("unavailable", 409, Error: "The conversation is no longer available for submission.");
                return await pane.SubmitExternalMessageAsync(text, cancellationToken);
            }
            finally { _externalMessagePending = false; }
        }
    }
}
