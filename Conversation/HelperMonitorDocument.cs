using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MultiTerminal.Terminal;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal.Conversation
{
    // A monitor shares its owner's backend. It never starts another model/session.
    public sealed class HelperMonitorDocument : DockContent
    {
        private readonly WebView2 _webView = new() { Dock = DockStyle.Fill };
        private readonly ConversationDocument _owner;
        private readonly string _helperId;
        private bool IsBoard => _helperId == null;
        internal bool MatchesHelper(string id) => _helperId != null && _helperId == id;
        private bool _ready;

        public HelperMonitorDocument(ConversationDocument owner, string helperId, string name)
        {
            _owner = owner;
            _helperId = helperId;
            Text = TabText = name + (IsBoard ? " - Task board" : " - Helper");
            DockAreas = DockAreas.DockBottom | DockAreas.DockLeft | DockAreas.DockRight | DockAreas.DockTop | DockAreas.Float | DockAreas.Document;
            Controls.Add(_webView);
            VisibleChanged += (_, _) => ApplyRendererMemoryTarget();
            SetTheme(owner.ActiveTheme);
            _webView.WebMessageReceived += async (_, args) =>
            {
                if (!args.Source.StartsWith("https://conversation.local/", StringComparison.OrdinalIgnoreCase)) return;
                try
                {
                    using var document = JsonDocument.Parse(args.WebMessageAsJson);
                    var root = document.RootElement;
                    string type = root.GetProperty("type").GetString();
                    if (type == "ready") { _ready = true; _owner.RefreshHelperMonitor(this); }
                    else if (type == "board" && IsBoard) _owner.HandleBoardMonitorAction(root);
                    else if (type == "helper" && root.GetProperty("id").GetString() == _helperId) await _owner.ReadHelperMonitorAsync(_helperId);
                    else if (type == "workspaceWorkerApproval" && MatchesHelper(root.GetProperty("workerId").GetString()))
                        await _owner.AnswerWorkspaceWorkerMonitorApprovalAsync(root);
                    else if (type == "workspaceWorkerStop" && MatchesHelper(root.GetProperty("id").GetString()))
                        await _owner.StopWorkspaceWorkerMonitorAsync(_helperId);
                    else if (type == "closeHelperView" && !IsBoard && root.GetProperty("id").GetString() == _helperId) _owner.CloseHelperView(_helperId);
                    else if (type == "openReference")
                        _owner.ShowArtifactLinkMenu(_webView, root, error => Post("helperRead", new { id = _helperId, error = error.Message }));
                    else if (type == "copy") Clipboard.SetText(root.GetProperty("text").GetString() ?? "");
                }
                catch (Exception error) { Post("helperRead", new { id = _helperId, error = error.Message }); }
            };
            Shown += async (_, _) =>
            {
                try
                {
                    await _webView.EnsureCoreWebView2Async(await WebView2EnvironmentCache.GetEnvironmentAsync());
                    if (IsDisposed) return;
                    ApplyRendererMemoryTarget();
                    _webView.CoreWebView2.SetVirtualHostNameToFolderMapping("conversation.local", Path.Combine(AppContext.BaseDirectory, "Conversation"), CoreWebView2HostResourceAccessKind.DenyCors);
                    _webView.CoreWebView2.NavigationStarting += (_, args) => { if (!args.Uri.StartsWith("https://conversation.local/", StringComparison.OrdinalIgnoreCase)) args.Cancel = true; };
                    _webView.CoreWebView2.NewWindowRequested += (_, args) => args.Handled = true;
                    string mode = IsBoard ? "board=1" : "helper=" + Uri.EscapeDataString(_helperId);
                    string theme = _owner.ActiveTheme.IsDark ? "dark" : "light";
                    _webView.CoreWebView2.Navigate($"https://conversation.local/index.html?{mode}&theme={theme}");
                }
                catch (Exception error) { MessageBox.Show(this, error.Message, "Helper monitor"); }
            };
        }

        internal void SetTheme(TerminalTheme theme)
        {
            BackColor = theme.Background;
            _webView.DefaultBackgroundColor = BackColor;
        }

        internal void ApplyRendererMemoryTarget()
        {
            if (IsDisposed || Disposing || _webView.CoreWebView2 is not CoreWebView2 core) return;
            var level = Visible && (Pane == null || Pane.ActiveContent == this)
                ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
            if (core.MemoryUsageTargetLevel != level) core.MemoryUsageTargetLevel = level;
        }

        internal void Post(string type, object data) => PostSerialized(JsonSerializer.Serialize(new { type, data }));

        internal void PostSerialized(string message)
        {
            if (_ready && !IsDisposed) _webView.CoreWebView2?.PostWebMessageAsJson(message);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _webView.Dispose();
            base.Dispose(disposing);
        }
    }

    public sealed partial class ConversationDocument
    {
        internal void RefreshHelperMonitor(HelperMonitorDocument monitor) => Bootstrap(monitor);
        internal System.Threading.Tasks.Task ReadHelperMonitorAsync(string id) => ReadHelperAsync(id);
        internal void HandleBoardMonitorAction(JsonElement request) => HandleBoardAction(request);
        internal System.Threading.Tasks.Task AnswerWorkspaceWorkerMonitorApprovalAsync(JsonElement request) => AnswerWorkspaceWorkerApprovalAsync(request);
        internal System.Threading.Tasks.Task StopWorkspaceWorkerMonitorAsync(string id) => StopWorkspaceWorkerAsync(id);

        private void OpenDockedBoard()
        {
            const string key = "__task_board";
            if (_monitors.TryGetValue(key, out var existing) && !existing.IsDisposed) { existing.Activate(); return; }
            if (DockPanel == null) throw new InvalidOperationException("Docking is unavailable in this window.");
            var board = new HelperMonitorDocument(this, null, _project.Name);
            _monitors[key] = board;
            board.FormClosed += (_, _) => _monitors.Remove(key);
            FormClosed += (_, _) => { if (!board.IsDisposed) board.Close(); };
            DockPanel.DockLeftPortion = 400;
            board.Show(DockPanel, DockState.DockLeft);
            DockPanel.UpdateDockWindowZOrder(DockStyle.Left, true);
            board.Activate();
        }

        internal void OpenHelperMonitor(string id)
        {
            if (id == null) throw new InvalidOperationException("Choose a helper in this conversation.");
            string name;
            if (_helpers.TryGetValue(id, out var helper)) name = String(helper, "name", "Helper");
            else if (WorkspaceSessions().FirstOrDefault(session => session.Id == id) is { } worker)
                name = _broker.GetProfile(worker.ProfileId)?.Profile?.DisplayName ?? worker.ProfileId;
            else throw new InvalidOperationException("Choose a helper in this conversation.");
            if (_monitors.TryGetValue(id, out var existing) && !existing.IsDisposed) { existing.Activate(); return; }
            if (DockPanel == null) throw new InvalidOperationException("Docking is unavailable in this window.");
            var monitor = new HelperMonitorDocument(this, id, name);
            _monitors[id] = monitor;
            monitor.FormClosed += (_, _) => _monitors.Remove(id);
            FormClosed += (_, _) => { if (!monitor.IsDisposed) monitor.Close(); };
            monitor.Show(DockPanel, DockState.DockBottom);
            monitor.Activate();
        }
    }
}
