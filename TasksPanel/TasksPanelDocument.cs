using System;
using System.Drawing;
using System.Windows.Forms;
using WeifenLuo.WinFormsUI.Docking;
using MultiTerminal.ChatPanel;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.TasksPanel
{
    /// <summary>
    /// Dockable document for the Tasks Panel - Kanban board for task management.
    /// </summary>
    public class TasksPanelDocument : DockContent
    {
        private TasksPanelControl _control;
        private MessageBroker _broker;
        private bool _isDarkTheme = true;
        private DockPane _expandedPane;

        /// <summary>
        /// Raised when the user requests to inject a task into a terminal.
        /// </summary>
        public event EventHandler<InjectMessageEventArgs> InjectRequested;
        public event Action<string, string, string> RunTaskRequested;
        internal event Action<string, string> OpenChatGptRequested;
        internal event Action<string, string> ArtifactRequested;

        /// <summary>
        /// Raised when the WebView2 zoom factor changes (e.g. Ctrl+wheel).
        /// </summary>
        public event EventHandler<double> ZoomChanged;

        /// <summary>
        /// Set the zoom factor for this panel. Forwards to the inner control.
        /// </summary>
        public void SetZoomFactor(double zoom) => _control?.SetZoomFactor(zoom);

        public TasksPanelDocument()
        {
            InitializeComponent();
            DockStateChanged += (_, _) =>
            {
                bool sideDocked = DockState is DockState.DockLeft or DockState.DockRight or DockState.DockLeftAutoHide or DockState.DockRightAutoHide;
                _control?.SetDockLayout(sideDocked, DockState == DockState.Hidden ? null : CollapseState);
                // Layout restoration also raises this event. Defer z-order changes until
                // DockPanel has finished restoring its saved collection of windows.
                if (IsHandleCreated && DockPanel != null && (DockState == DockState.DockLeft || DockState == DockState.DockRight))
                    BeginInvoke((Action)(() =>
                    {
                        if (!IsDisposed && DockPanel != null && (DockState == DockState.DockLeft || DockState == DockState.DockRight))
                            DockPanel.UpdateDockWindowZOrder(DockState == DockState.DockLeft ? DockStyle.Left : DockStyle.Right, true);
                    }));
            };
        }

        private void InitializeComponent()
        {
            Text = "Tasks";
            TabText = "Tasks";
            DockAreas = DockAreas.DockLeft | DockAreas.DockRight | DockAreas.DockBottom |
                        DockAreas.DockTop | DockAreas.Float | DockAreas.Document;
            ShowHint = DockState.DockRight;
            Icon = SystemIcons.Application;
            CloseButtonVisible = true;
            HideOnClose = true; // Prevent disposal when closed - allows reopening via toggle button

            _control = new TasksPanelControl
            {
                Dock = DockStyle.Fill
            };

            // Wire up inject event from control
            _control.InjectRequested += (s, e) => InjectRequested?.Invoke(this, e);
            _control.RunTaskRequested += (taskId, profileId, kind) => RunTaskRequested?.Invoke(taskId, profileId, kind);
            _control.OpenChatGptRequested += (projectId, taskId) => OpenChatGptRequested?.Invoke(projectId, taskId);
            _control.ArtifactRequested += (projectId, target) => ArtifactRequested?.Invoke(projectId, target);
            _control.ZoomChanged += (s, zoom) => ZoomChanged?.Invoke(this, zoom);
            _control.CollapseRequested += collapsed => SetCollapsed(collapsed);

            Controls.Add(_control);
        }

        private bool? CollapseState => VisibleState switch
        {
            DockState.DockLeftAutoHide or DockState.DockRightAutoHide or DockState.DockTopAutoHide or DockState.DockBottomAutoHide => true,
            DockState.DockLeft or DockState.DockRight or DockState.DockTop or DockState.DockBottom => false,
            _ => null
        };

        internal bool SetCollapsed(bool collapsed)
        {
            if (DockPanel == null || CollapseState is not bool current || current == collapsed) return false;

            // Change this content's mode so other tabs sharing the pane keep their docked placement.
            var dock = DockPanel;
            var target = VisibleState switch
            {
                DockState.DockLeft => DockState.DockLeftAutoHide,
                DockState.DockRight => DockState.DockRightAutoHide,
                DockState.DockTop => DockState.DockTopAutoHide,
                DockState.DockBottom => DockState.DockBottomAutoHide,
                DockState.DockLeftAutoHide => DockState.DockLeft,
                DockState.DockRightAutoHide => DockState.DockRight,
                DockState.DockTopAutoHide => DockState.DockTop,
                DockState.DockBottomAutoHide => DockState.DockBottom,
                _ => VisibleState
            };
            if (collapsed) _expandedPane = Pane;
            if (!collapsed && _expandedPane is { IsDisposed: false } previous &&
                previous.DockPanel == dock && previous.DockState == target)
                Show(previous, null);
            else
                DockState = target;
            if (!collapsed) Activate();
            else if (ReferenceEquals(dock.ActiveAutoHideContent, this)) dock.ActiveAutoHideContent = null;
            return true;
        }

        /// <summary>
        /// Initialize the tasks panel with the MessageBroker for task operations.
        /// </summary>
        public void Initialize(MessageBroker broker, ActivityService activityService = null, SettingsService settings = null)
        {
            _broker = broker;
            _control?.Initialize(broker, activityService, settings);
        }

        /// <summary>
        /// Set the debug log service for internal debug panel logging.
        /// </summary>
        public void SetDebugLogService(DebugLogService debugLogService)
        {
            _control?.SetDebugLogService(debugLogService);
        }

        /// <summary>
        /// Apply theme to the panel.
        /// </summary>
        public void ApplyTheme(bool isDark)
        {
            _isDarkTheme = isDark;
            BackColor = isDark ? Color.FromArgb(30, 30, 30) : Color.FromArgb(240, 240, 240);
            _control?.ApplyTheme(isDark);
        }

        /// <summary>
        /// Refresh the projects dropdown after ProjectService is available.
        /// </summary>
        public void RefreshProjects()
        {
            _control?.RefreshProjects();
        }

        /// <summary>
        /// Sets the font size for the tasks panel.
        /// </summary>
        public void SetFontSize(float size)
        {
            _control?.SetFontSize(size);
        }

        /// <summary>
        /// Open the Code Review overlay for a task. Triggered externally (e.g. from
        /// the Git tab's diff popup escalation button). The webview JS handles the
        /// actual overlay open via its existing <c>openCodeReview(taskId)</c> path.
        /// When <paramref name="filePath"/> is non-empty, the overlay pre-selects
        /// the matching linked-file tab instead of defaulting to the first file.
        /// </summary>
        public void OpenCodeReview(string taskId, string filePath = null)
        {
            _control?.OpenCodeReview(taskId, filePath);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _control?.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override string GetPersistString()
        {
            return "TasksPanel";
        }
    }
}
