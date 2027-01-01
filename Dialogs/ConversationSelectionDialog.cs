using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Text.Json;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using MultiTerminal.Terminal;

namespace MultiTerminal.Dialogs
{
    /// <summary>Chooses saved conversation panes without starting their native sessions.</summary>
    internal sealed class ConversationSelectionDialog : Form
    {
        private readonly CheckedListBox _checkedList = new() { CheckOnClick = true, Dock = DockStyle.Fill };
        private readonly ListBox _list = new() { Dock = DockStyle.Fill };
        private readonly List<ConversationSession> _sessions;
        private readonly List<ConversationSession> _visibleSessions = new();

        internal IReadOnlyList<ConversationSession> Selected => _checkedList.CheckedIndices.Cast<int>().Select(index => _sessions[index]).ToArray();
        internal ConversationSession LaunchSelection { get; private set; }
        internal bool BrowseCodexDesktop { get; private set; }

        internal ConversationSelectionDialog(string title, IEnumerable<ConversationSession> sessions, bool startup,
            TerminalTheme theme = null, IReadOnlySet<string> openIds = null, bool nativeAntigravity = false)
        {
            theme ??= TerminalTheme.Light;
            BackColor = theme.ToolbarBackground;
            ForeColor = theme.ToolbarForeground;
            _checkedList.BackColor = _list.BackColor = theme.Background;
            _checkedList.ForeColor = _list.ForeColor = theme.Foreground;
            _sessions = sessions.ToList();
            Text = title;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(740, 390);
            MinimumSize = new Size(520, 280);
            ShowInTaskbar = false;
            string Label(ConversationSession session) =>
                (openIds?.Contains(session.Id) == true ? "Open  ·  " : "") +
                $"{ContextLabel(session)}  ·  {session.ProjectName ?? session.ProjectId}  ·  {session.Title}  ·  {session.UpdatedUtc.ToLocalTime():g}" +
                (session.Provider == "antigravity" ? "  ·  Antigravity" : "");
            if (startup)
                foreach (var session in _sessions) _checkedList.Items.Add(Label(session), true);
            var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 46, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
            Controls.Add(startup ? _checkedList : _list);
            Controls.Add(buttons);
            void Button(string text, Action action)
            {
                var button = new Button
                {
                    Text = text,
                    AutoSize = true,
                    BackColor = theme.Background,
                    ForeColor = theme.Foreground,
                    FlatStyle = FlatStyle.Flat
                };
                button.Click += (_, _) => action();
                buttons.Controls.Add(button);
            }
            if (startup)
            {
                Button("Restore selected", () => { DialogResult = DialogResult.OK; Close(); });
                Button("Skip restore", () => { DialogResult = DialogResult.Cancel; Close(); });
            }
            else
            {
                var search = new TextBox
                {
                    Dock = DockStyle.Top, PlaceholderText = "Search saved conversations",
                    AccessibleName = "Search saved conversations",
                    BackColor = theme.Background, ForeColor = theme.Foreground
                };
                Controls.Add(search);

                void Filter()
                {
                    string query = search.Text.Trim();
                    _visibleSessions.Clear();
                    _list.BeginUpdate();
                    try
                    {
                        _list.Items.Clear();
                        foreach (var session in _sessions)
                        {
                            string label = Label(session);
                            if (query.Length > 0 && !label.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
                            _visibleSessions.Add(session);
                            _list.Items.Add(label);
                        }
                        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
                    }
                    finally { _list.EndUpdate(); }
                }

                void OpenSelected()
                {
                    if (_list.SelectedIndex < 0) return;
                    LaunchSelection = _visibleSessions[_list.SelectedIndex];
                    DialogResult = DialogResult.OK;
                    Close();
                }

                search.TextChanged += (_, _) => Filter();
                _list.DoubleClick += (_, _) => OpenSelected();
                Filter();
                if (!nativeAntigravity)
                {
                    Button("New conversation", () => { LaunchSelection = null; DialogResult = DialogResult.OK; Close(); });
                    if (_sessions.Count > 0)
                        Button("Continue latest", () => { LaunchSelection = _sessions[0]; DialogResult = DialogResult.OK; Close(); });
                }
                Button("Open selected", OpenSelected);
                if (!nativeAntigravity)
                {
                    Button("Codex Desktop history", () => { BrowseCodexDesktop = true; DialogResult = DialogResult.OK; Close(); });
                }
                Button("Cancel", () => { DialogResult = DialogResult.Cancel; Close(); });
            }
        }

        internal static ConversationSession ChooseAntigravity(IWin32Window owner, IReadOnlyList<ConversationSession> sessions, TerminalTheme theme)
        {
            using var dialog = new ConversationSelectionDialog("Antigravity history", sessions, false, theme, nativeAntigravity: true);
            return dialog.ShowDialog(owner) == DialogResult.OK ? dialog.LaunchSelection : null;
        }

        // Use the lead's most recent saved context report, as in the live conversation header.
        private static string ContextLabel(ConversationSession session)
        {
            const string unavailable = "Context —";
            if (string.IsNullOrEmpty(session.ThreadId) || session.TokenUsage == null ||
                !session.TokenUsage.TryGetValue(session.ThreadId, out var usage) ||
                usage.ValueKind != JsonValueKind.Object ||
                !usage.TryGetProperty("last", out var last) || last.ValueKind != JsonValueKind.Object ||
                !last.TryGetProperty("totalTokens", out var count) || count.ValueKind != JsonValueKind.Number ||
                !usage.TryGetProperty("modelContextWindow", out var size) || size.ValueKind != JsonValueKind.Number ||
                !count.TryGetDouble(out double tokens) || !double.IsFinite(tokens) || tokens < 0 ||
                !size.TryGetDouble(out double capacity) || !double.IsFinite(capacity) || capacity <= 0)
                return unavailable;

            double percent = Math.Round(Math.Min(1, tokens / capacity) * 100, MidpointRounding.AwayFromZero);
            return $"Context {percent:0}%";
        }

        internal static HashSet<string> ChooseRestore(IWin32Window owner, IReadOnlyList<ConversationSession> sessions, TerminalTheme theme)
        {
            using var dialog = new ConversationSelectionDialog("Restore conversations", sessions, true, theme);
            return dialog.ShowDialog(owner) == DialogResult.OK
                ? dialog.Selected.Select(session => session.Id).ToHashSet(StringComparer.Ordinal)
                : new HashSet<string>(StringComparer.Ordinal);
        }

        internal static bool ChooseLaunch(IWin32Window owner, IReadOnlyList<ConversationSession> sessions, TerminalTheme theme,
            out ConversationSession selected, out bool browseCodexDesktop, IReadOnlySet<string> openIds = null, string projectName = null)
        {
            string title = string.IsNullOrWhiteSpace(projectName) ? "Project conversations" : $"{projectName} conversations";
            using var dialog = new ConversationSelectionDialog(title, sessions, false, theme, openIds);
            bool accepted = dialog.ShowDialog(owner) == DialogResult.OK;
            selected = dialog.LaunchSelection;
            browseCodexDesktop = dialog.BrowseCodexDesktop;
            return accepted;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _checkedList.Dispose(); _list.Dispose(); }
            base.Dispose(disposing);
        }
    }
}
