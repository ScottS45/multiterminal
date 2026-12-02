using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using MultiTerminal.Terminal;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal.FilePreviewPanel
{
    /// <summary>Dockable viewer for files explicitly opened through a project or conversation.</summary>
    public class FilePreviewPanelDocument : DockContent
    {
        private const string PreviewUrl = "https://file-preview.local/file-preview.html";
        private const int UseImmersiveDarkMode = 20;
        private const string MarkdownUrl = "https://file-preview.local/markdown.js";
        private readonly WebView2 _webView = new() { Dock = DockStyle.Fill, Name = "filePreviewWebView" };
        private readonly List<(string Path, string Root)> _documents = new();
        private IReadOnlyList<(string Path, string Root)> _images;
        private (string Path, string Root) _current;
        private Services.DebugLogService _debugLog;
        private readonly bool _isPopup;
        private string _shellUrl;
        private bool _ready;
        private bool _previewReleased;
        internal event Action<string, string> DockedPreviewRequested;
        private bool _isDarkTheme = true;
        private DockState? _priorDockState;

        public string CurrentFilePath => _current.Path;

        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public Services.DebugLogService DebugLogService { set => _debugLog = value; }

        public FilePreviewPanelDocument() : this(false) { }

        internal FilePreviewPanelDocument(bool isPopup)
        {
            _isPopup = isPopup;
            Text = TabText = "File Preview";
            DockAreas = DockAreas.DockLeft | DockAreas.DockRight | DockAreas.DockBottom |
                        DockAreas.DockTop | DockAreas.Float | DockAreas.Document;
            ShowHint = DockState.DockBottom;
            Icon = SystemIcons.Application;
            HideOnClose = !isPopup;
            if (isPopup)
            {
                Text = "Artifact Preview";
                ShowInTaskbar = false;
                StartPosition = FormStartPosition.CenterParent;
                ClientSize = new Size(1050, 720);
                MinimumSize = new Size(480, 320);
            }
            ApplyTheme(true);
            Controls.Add(_webView);
            DockStateChanged += (_, _) => UpdatePreviewVisibility();
            VisibleChanged += (_, _) => UpdatePreviewVisibility();
            Shown += async (_, _) =>
            {
                try
                {
                    var environment = await WebView2EnvironmentCache.GetEnvironmentAsync();
                    if (IsDisposed || Disposing) return;
                    await _webView.EnsureCoreWebView2Async(environment);
                    if (IsDisposed) return;
                    _shellUrl = PreviewUrl + (_isDarkTheme ? "?theme=dark" : "?theme=light");
                    ConfigurePreview(environment);
                    _webView.CoreWebView2.Navigate(_shellUrl);
                }
                catch (Exception error)
                {
                    _debugLog?.Error("FilePreview", error.Message);
                    if (!IsDisposed) MessageBox.Show(this, error.Message, "File Preview");
                }
            };
        }

        private void UpdatePreviewVisibility()
        {
            if (!_ready || IsDisposed || Disposing || _webView.CoreWebView2 is not CoreWebView2 core) return;
            var level = Visible ? CoreWebView2MemoryUsageTargetLevel.Normal : CoreWebView2MemoryUsageTargetLevel.Low;
            if (core.MemoryUsageTargetLevel != level) core.MemoryUsageTargetLevel = level;
            // Hide-on-close keeps the viewer and its tabs. Release the rendered file until it is visible again.
            if (DockState == DockState.Hidden && !_previewReleased)
            {
                _previewReleased = true;
                Send("parked:");
            }
            else if (_previewReleased && Visible && DockState != DockState.Hidden)
            {
                _previewReleased = false;
                PublishDocument();
            }
        }

        private void ConfigurePreview(CoreWebView2Environment environment)
        {
            var core = _webView.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreHostObjectsAllowed = false;
            core.Settings.IsStatusBarEnabled = false;

            // The shell and its parser are the only network-shaped resources served to this browser.
            // Preview documents have a separate sandboxed frame and receive no application bridge.
            core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
            core.WebResourceRequested += (_, args) =>
            {
                string resource = args.Request.Uri switch
                {
                    var url when url == _shellUrl => Path.Combine(AppContext.BaseDirectory, "FilePreviewPanel", "file-preview.html"),
                    MarkdownUrl => Path.Combine(AppContext.BaseDirectory, "Conversation", "markdown.js"),
                    _ => null
                };
                if (resource != null && File.Exists(resource))
                {
                    string mime = args.Request.Uri == _shellUrl ? "text/html" : "text/javascript";
                    args.Response = environment.CreateWebResourceResponse(File.OpenRead(resource), 200, "OK",
                        $"Content-Type: {mime}; charset=utf-8\r\nX-Content-Type-Options: nosniff");
                    return;
                }

                args.Response = environment.CreateWebResourceResponse(null, 403, "Blocked", "");
            };
            core.NavigationStarting += (_, args) => args.Cancel = args.Uri != _shellUrl;
            core.FrameNavigationStarting += (_, args) => args.Cancel = args.Uri != "about:srcdoc" && args.Uri != "about:blank";
            core.NewWindowRequested += (_, args) => args.Handled = true;
            core.DownloadStarting += (_, args) => { args.Cancel = true; args.Handled = true; };
            core.PermissionRequested += (_, args) => args.State = CoreWebView2PermissionState.Deny;
            core.WebMessageReceived += OnWebMessage;
        }

        public void PreviewFile(string filePath, string artifactRoot = null,
            IReadOnlyList<(string Path, string Root)> images = null)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
            _images = images;
            SelectDocument((filePath, artifactRoot));
        }

        private void SelectDocument((string Path, string Root) document)
        {
            _current = document;
            if (!_documents.Contains(_current)) _documents.Add(_current);
            if (_documents.Count > 20) _documents.RemoveAt(0);
            if (_ready) PublishDocument();
        }

        private int CurrentImageIndex()
        {
            if (_images != null)
                for (int index = 0; index < _images.Count; index++)
                    if (string.Equals(_images[index].Path, _current.Path, StringComparison.OrdinalIgnoreCase)) return index;
            return -1;
        }

        private void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs args)
        {
            if (args.Source != _shellUrl) return;
            try
            {
                using var message = JsonDocument.Parse(args.WebMessageAsJson);
                var request = message.RootElement;
                string type = request.GetProperty("type").GetString();
                if (type == "ready")
                {
                    _ready = true;
                    ApplyTheme(_isDarkTheme);
                    Send("popup:" + (_isPopup ? "true" : "false"));
                    UpdatePreviewVisibility();
                    PublishDocument();
                }
                else if (_ready)
                {
                    HandleAction(type, request);
                }
            }
            catch (Exception error)
            {
                _debugLog?.Error("FilePreview", error.Message);
                MessageBox.Show(this, error.Message, "File Preview");
            }
        }

        // Browser actions select already-open tabs. Paths supplied by web content are never used.
        private void HandleAction(string type, JsonElement request)
        {
            if (_current.Path == null) return;
            switch (type)
            {
                case "select":
                    int index = request.GetProperty("index").GetInt32();
                    if (index >= 0 && index < _documents.Count)
                    {
                        _current = _documents[index];
                        PublishDocument();
                    }
                    break;
                case "close":
                    _documents.Remove(_current);
                    _current = _documents.Count > 0 ? _documents[^1] : default;
                    if (_isPopup && _current.Path == null) Close();
                    else PublishDocument();
                    break;
                case "previousImage":
                case "nextImage":
                    int imageIndex = CurrentImageIndex();
                    if (imageIndex < 0) break;
                    int destination = imageIndex + (type == "nextImage" ? 1 : -1);
                    if (destination >= 0 && destination < _images.Count) SelectDocument(_images[destination]);
                    break;
                case "dockPreview" when _isPopup:
                    DockedPreviewRequested?.Invoke(_current.Path, _current.Root);
                    Close();
                    break;
                case "copyPath": Clipboard.SetText(_current.Path); break;
                case "refresh": PublishDocument(); break;
                case "zoomIn": _webView.ZoomFactor = Math.Min(3, _webView.ZoomFactor + .1); break;
                case "zoomOut": _webView.ZoomFactor = Math.Max(.5, _webView.ZoomFactor - .1); break;
                case "zoomReset": _webView.ZoomFactor = 1; break;
                case "maximize":
                    if (_isPopup)
                    {
                        WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
                        break;
                    }
                    if (_priorDockState is DockState prior)
                    {
                        DockState = prior;
                        _priorDockState = null;
                    }
                    else if (DockState != DockState.Document)
                    {
                        _priorDockState = DockState;
                        DockState = DockState.Document;
                    }
                    break;
                case "openExternal":
                case "openFolder":
                    string root = _current.Root ?? Path.GetDirectoryName(_current.Path);
                    string path = ArtifactPath.Resolve(root, _current.Path);
                    if (path == null) return;
                    if (type == "openFolder") path = Path.GetDirectoryName(path);
                    using (Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })) { }
                    break;
            }
        }

        private void PublishDocument()
        {
            if (_previewReleased || DockState == DockState.Hidden) return;
            int active = _documents.IndexOf(_current);
            Send("tabs:" + JsonSerializer.Serialize(new { active, titles = _documents.Select(document => Path.GetFileName(document.Path)) }));
            Send("images:" + JsonSerializer.Serialize(new { index = CurrentImageIndex(), count = _images?.Count ?? 0 }));
            if (_current.Path == null) { Send("welcome:"); return; }
            try
            {
                var (path, root) = _current;
                string mime = ArtifactPath.ImageMime(path);
                if (Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
                {
                    SendFile("[Use Open externally to view this PDF.]", false);
                    return;
                }

                using var source = root == null ? File.OpenRead(path) : ArtifactPath.OpenRead(root, path);
                int maxSize = mime == null ? 512 * 1024 : 20 * 1024 * 1024;
                if (source.Length > maxSize)
                {
                    SendFile(mime == null ? "[File too large to display (>512 KB)]" : "[Image too large to display (>20 MB)]", false);
                    return;
                }

                if (mime == null)
                {
                    using var reader = new StreamReader(source, Encoding.UTF8);
                    SendFile(reader.ReadToEnd(), false);
                }
                else
                {
                    var bytes = new byte[source.Length];
                    source.ReadExactly(bytes);
                    SendFile($"data:{mime};base64,{Convert.ToBase64String(bytes)}", true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                _debugLog?.Error("FilePreview", error.Message);
                SendFile("[Unable to read the file.]", false);
            }
        }

        private void SendFile(string content, bool isBinary) =>
            Send("fileContent:" + JsonSerializer.Serialize(new { path = _current.Path, isBinary, content }));

        private void Send(string message)
        {
            if (_ready && !IsDisposed) _webView.CoreWebView2.PostWebMessageAsString(message);
        }

        public void ApplyTheme(bool isDark)
        {
            _isDarkTheme = isDark;
            BackColor = isDark ? TerminalTheme.Dark.Background : TerminalTheme.Light.Background;
            _webView.DefaultBackgroundColor = BackColor;
            if (_isPopup && IsHandleCreated) ApplyCaptionTheme();
            Send($"theme:{(isDark ? "dark" : "light")}");
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            if (_isPopup) ApplyCaptionTheme();
        }

        // Use the application's theme for the native caption without changing the WebView profile or artifact.
        private void ApplyCaptionTheme()
        {
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000)) return;
            int enabled = _isDarkTheme ? 1 : 0;
            _ = DwmSetWindowAttribute(Handle, UseImmersiveDarkMode, ref enabled, sizeof(int));
        }

        [DllImport("dwmapi.dll", ExactSpelling = true)]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

        public void SetFontSize(float size) => Send(FormattableString.Invariant($"fontSize:{Math.Clamp(size, 8f, 14f)}"));

        protected override string GetPersistString() => "FilePreviewPanel";

        protected override void Dispose(bool disposing)
        {
            if (disposing) _webView.Dispose();
            base.Dispose(disposing);
        }
    }
}

