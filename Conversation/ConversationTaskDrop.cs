using System;
using System.Drawing;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.TasksPanel;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private TaskDropSurface _taskDropTarget;
        private TaskDropCaption _taskDropCaption;
        private Font _taskDropCaptionFont;
        private TaskCompletionSource<bool> _taskDropRendererReady;
        private const int LayeredWindow = 0x00080000;

        // WebView2 owns ordinary file drops. Cover it with a native target only during a board drag.
        private void AddTaskDropTarget()
        {
            _taskDropTarget = new TaskDropSurface
            {
                Dock = DockStyle.Fill,
                Visible = false,
                AllowDrop = true,
                BackColor = Color.FromArgb(20, 95, 225)
            };
            _taskDropCaptionFont = new Font(Font.FontFamily, 48, FontStyle.Bold);
            _taskDropCaption = new TaskDropCaption
            {
                Visible = false,
                AllowDrop = true,
                AutoSize = false,
                Font = _taskDropCaptionFont,
                Text = "Drop here",
                ForeColor = Color.White,
                BackColor = Color.Magenta
            };
            // The lettering stays opaque above the tint and also accepts the card.
            foreach (var target in new Control[] { _taskDropTarget, _taskDropCaption })
            {
                target.DragEnter += OnTaskDragOver;
                target.DragOver += OnTaskDragOver;
                target.DragDrop += OnConversationTaskDrop;
            }
            Controls.Add(_taskDropTarget);
            Controls.Add(_taskDropCaption);
            ClientSizeChanged += OnTaskDropClientSizeChanged;
            TasksPanelControl.TaskDragActivityChanged += ShowTaskDropTarget;
        }

        private void ShowTaskDropTarget(bool active)
        {
            if (_disposing) return;
            if (active)
            {
                _taskDropTarget.BringToFront();
                PositionTaskDropCaption();
                _taskDropCaption.BringToFront();
            }
            _taskDropTarget.Visible = active;
            _taskDropCaption.Visible = active;
        }

        private void OnTaskDropClientSizeChanged(object sender, EventArgs e)
        {
            if (_taskDropCaption.Visible) PositionTaskDropCaption();
        }

        private void PositionTaskDropCaption()
        {
            int margin = LogicalToDeviceUnits(12);
            int width = Math.Min(LogicalToDeviceUnits(440), Math.Max(0, ClientSize.Width - margin * 2));
            int height = Math.Min(LogicalToDeviceUnits(116), Math.Max(0, ClientSize.Height - margin * 2));
            _taskDropCaption.SetBounds((ClientSize.Width - width) / 2, (ClientSize.Height - height) / 2, width, height);
        }

        private void RemoveTaskDropTarget()
        {
            TasksPanelControl.TaskDragActivityChanged -= ShowTaskDropTarget;
            ClientSizeChanged -= OnTaskDropClientSizeChanged;
            _taskDropCaption?.Dispose();
            _taskDropCaptionFont?.Dispose();
            _taskDropTarget?.Dispose();
        }

        private void OnTaskDragOver(object sender, DragEventArgs args) => args.Effect = TaskDropEffect(args);

        private sealed class TaskDropSurface : Panel
        {
            private const uint UseAlpha = 2;

            protected override CreateParams CreateParams
            {
                get
                {
                    var parameters = base.CreateParams;
                    parameters.ExStyle |= LayeredWindow;
                    return parameters;
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                // The approved blue tint is 26% opaque. Nonzero alpha keeps the full area available for drops.
                SetLayeredWindowAttributes(Handle, 0, 66, UseAlpha);
            }
        }

        private sealed class TaskDropCaption : Label
        {
            private const uint UseColorKey = 1;

            protected override CreateParams CreateParams
            {
                get
                {
                    var parameters = base.CreateParams;
                    parameters.ExStyle |= LayeredWindow;
                    return parameters;
                }
            }

            protected override void OnHandleCreated(EventArgs e)
            {
                base.OnHandleCreated(e);
                // Remove every background pixel so there is no box behind the lettering.
                SetLayeredWindowAttributes(Handle, (uint)ColorTranslator.ToWin32(BackColor), 255, UseColorKey);
            }

            protected override void OnPaint(PaintEventArgs e)
            {
                // Avoid blending text edges into the transparent color key.
                e.Graphics.TextRenderingHint = TextRenderingHint.SingleBitPerPixelGridFit;
                using var format = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
                using var text = new SolidBrush(ForeColor);
                e.Graphics.DrawString(Text, Font, text, ClientRectangle, format);
            }
        }

        [DllImport("user32.dll", ExactSpelling = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetLayeredWindowAttributes(IntPtr window, uint colorKey, byte alpha, uint flags);

        internal static DragDropEffects TaskDropEffect(DragEventArgs args)
        {
            var effect = (args.AllowedEffect & DragDropEffects.Copy) != 0
                ? DragDropEffects.Copy : args.AllowedEffect & DragDropEffects.Move;
            return effect != DragDropEffects.None &&
                TasksPanelControl.TryGetPendingDragData(out var id, out _, out var revision) &&
                TasksPanelControl.MatchesTaskDrag(args.Data, id, revision)
                    ? effect : DragDropEffects.None;
        }

        private async void OnConversationTaskDrop(object sender, DragEventArgs args) => await ReceiveTaskDropAsync(args);

        internal async Task ReceiveTaskDropAsync(DragEventArgs args)
        {
            args.Effect = TaskDropEffect(args);
            if (args.Effect == DragDropEffects.None ||
                !TasksPanelControl.TryGetPendingDragData(out var id, out _, out var revision)) return;
            await StartPendingDropAsync(id, revision);
        }

        private async Task ReceiveBrowserTaskDropAsync(string payload)
        {
            // WebView2 can directly deliver the board's typed drag before the native handoff.
            if (TasksPanelControl.TryGetPendingDragData(out var id, out _, out var revision) &&
                TasksPanelControl.MatchesTaskDragText(payload, id, revision))
                await StartPendingDropAsync(id, revision);
        }

        private async Task StartPendingDropAsync(string id, string revision)
        {
            // Capture the payload before returning from the native drag loop.
            TasksPanelControl.ClearPendingDragData();
            try
            {
                if (_disposing) return;
                // A restored tab may not have loaded its composer yet.
                var loading = !_ready
                    ? _taskDropRendererReady ??= new(TaskCreationOptions.RunContinuationsAsynchronously)
                    : null;
                Activate();
                if (loading != null) await loading.Task.WaitAsync(TimeSpan.FromSeconds(10));
                if (_disposing) return;
                // Use the same composer selection as Send, without reading draft text or attachments.
                using var selection = JsonDocument.Parse(await _webView.ExecuteScriptAsync("conversationSelection()"));
                if (selection.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("The conversation is not ready to receive a task.");
                await StartDroppedTaskAsync(id, revision, selection.RootElement);
            }
            catch (Exception error) { Post("error", new { message = error.Message }); }
        }

        // Use the current conversation settings and a freshly resolved board card.
        // The drop is an explicit send, separate from anything in the message composer.
        private async Task StartDroppedTaskAsync(string id, string revision, JsonElement selection)
        {
            if (_session.Provider == "local" || String(selection, "provider") == "local")
                throw new InvalidOperationException("Use Review with Qwen4 from the conversation that owns the task.");
            if (String(selection, "provider", _session.Provider) == "chatgpt")
                throw new InvalidOperationException("Use Open ChatGPT on the task card to discuss it without claiming the task.");
            if (!_ready || !CanCloseWithoutInterrupting || _goalCommandRunning || _nativeCommandPanelOpen ||
                !_goalAutoClear.IsCompleted || _conversationGoal?.Status == "active" || _leadNativeWait != null ||
                _antigravityOpening != null)
                throw new InvalidOperationException("Wait for this conversation and its helpers to finish before dropping a task.");
            if (_session.Delegation != null)
                throw new InvalidOperationException("Drop the card into a lead conversation.");
            EnsureAttachmentsReady();
            if (!Directory.Exists(_session.WorkingDirectory))
                throw new DirectoryNotFoundException("The conversation's working folder is unavailable.");

            string previousId = _session.TaskId;
            var previous = previousId == null ? null : _broker.GetTask(previousId);
            var task = _broker.GetTask(id);
            ValidateDroppedTask(task, revision, ProjectId, previousId, previous);
            string prompt = TaskRunPrompt(task);

            bool borrowedOwnership = _ownership == null;
            EnsureOwnership();
            var originalSelection = (_session.ProfileId, _session.Provider, _session.Model, _session.Effort);
            bool bound = false;
            FileStream pendingLock = null;
            try
            {
                pendingLock = _store.AcquireTaskOwnership(ProjectId, task.Id);
                ApplyConversationSelection(selection);
                RegisterIdentity();
                bool assignedProfile = !string.IsNullOrEmpty(_session.ProfileId) &&
                    string.Equals(task.Assignee, _session.ProfileId, StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrEmpty(task.Assignee) && !assignedProfile &&
                    !string.Equals(task.Assignee, _identity, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("This card is assigned to another agent. Reassign it on the Task Board first.");
                if (_broker.GetTasks(ProjectId).Any(card => card.Id != id && card.Status == "in_progress" &&
                    string.Equals(card.Assignee, _identity, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Finish or hand off this conversation's existing task before dropping another.");

                // The provider's standing instructions can contain the previous card ID.
                // Resume the same idle thread with the new assignment instructions on Send.
                if (_codex != null && !_codex.TerminateOwnedProcess())
                    throw new InvalidOperationException("The idle Codex connection could not be released. Try again once it has stopped.");
                var codex = _codex;
                _codex = null;
                _threadReady = false;
                codex?.Dispose();
                DisconnectAntigravity();

                // Persist the card claim at the captured revision before binding or sending.
                var claim = _broker.ClaimTask(task.Id, _identity, allowReassign: assignedProfile,
                    expectedProjectId: ProjectId, expectedTodoRevision: task.UpdatedAt);
                if (!claim.Success) throw new InvalidOperationException(claim.Error);

                if (previousId != null)
                {
                    if (!_session.PreviousTaskIds.Contains(previousId)) _session.PreviousTaskIds.Add(previousId);
                    _store.ReleaseTaskOwnership(_ownership, ProjectId, previousId);
                }
                _session.TaskId = task.Id;
                _session.FollowUpNeedsSignOff = false;
                _observedTaskStatus = "in_progress";
                _ownership.Add(pendingLock);
                pendingLock = null;
                bound = true;
                _dirty = true;
                SaveIfDirty();
                PublishBoard();
            }
            finally
            {
                pendingLock?.Dispose();
                if (!bound)
                {
                    (_session.ProfileId, _session.Provider, _session.Model, _session.Effort) = originalSelection;
                    if (borrowedOwnership) ReleaseOwnership();
                }
            }

            // Send rechecks ownership and an active assignment before starting a provider turn.
            await SendAsync(JsonSerializer.SerializeToElement(new
            {
                text = prompt, profileId = _session.ProfileId, provider = _session.Provider,
                model = _session.Model, effort = _session.Effort
            }), external: true);
        }

        // Reuse the board's revision rule before any ownership or provider changes.
        internal static void ValidateDroppedTask(KanbanTask task, string revision, string projectId, string previousId, KanbanTask previous)
        {
            if (task == null || task.ProjectId != projectId)
                throw new InvalidOperationException("Drop a task from this conversation's project.");
            if (task.Status != "todo" || task.IsQuickTask)
                throw new InvalidOperationException("Drop a regular To Do card to start work.");
            ValidateBoardRevision("run", revision, task.UpdatedAt);
            if (previousId != null && (previousId == task.Id || previous?.Status != "done" || previous.ProjectId != projectId))
                throw new InvalidOperationException("Finish the conversation's current task before dropping another.");
        }
    }
}
