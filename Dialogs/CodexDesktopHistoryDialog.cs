using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using MultiTerminal.Terminal;

namespace MultiTerminal.Dialogs
{
    internal sealed class CodexDesktopHistoryDialog : Form
    {
        private readonly NativeCodexHistory _history;
        private readonly CancellationTokenSource _lifetime = new();
        // Form owns these child controls and disposes the control tree.
#pragma warning disable CA2213
        private readonly ListBox _chats = new() { Dock = DockStyle.Fill, AccessibleName = "Codex Desktop chats" };
        private readonly TextBox _preview = new()
        {
            Dock = DockStyle.Fill, ReadOnly = true, Multiline = true, ScrollBars = ScrollBars.Vertical, MaxLength = int.MaxValue,
            AccessibleName = "Read-only conversation history"
        };
        private readonly TextBox _search = new() { Dock = DockStyle.Top, PlaceholderText = "Search chat titles", AccessibleName = "Search chat titles" };
        private readonly CheckBox _archived = new() { Text = "Include archived", AutoSize = true, Dock = DockStyle.Top };
        private readonly Button _older = new() { Text = "Load older messages", AutoSize = true, Enabled = false };
        private readonly Button _continue = new() { Text = "Continue in MultiTerminal", AutoSize = true, Enabled = false };
        private readonly Label _status = new() { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(6) };
#pragma warning restore CA2213
        private List<DesktopChat> _listed = new();
        private List<ConversationMessage> _messages = new();
        private bool _busy;
        private bool _filtering;
        private DesktopChat _readChat;
        private string _cursor;

        internal DesktopChat SelectedChat { get; private set; }
        internal IReadOnlyList<ConversationMessage> SelectedMessages { get; private set; }

        internal CodexDesktopHistoryDialog(string projectName, NativeCodexHistory history, TerminalTheme theme)
        {
            _history = history;
            Text = $"Codex Desktop history · {projectName}";
            BackColor = theme.ToolbarBackground;
            ForeColor = theme.ToolbarForeground;
            foreach (Control control in new Control[] { _chats, _preview, _search })
            {
                control.BackColor = theme.Background;
                control.ForeColor = theme.Foreground;
            }
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(950, 580);
            MinimumSize = new Size(660, 380);
            ShowInTaskbar = false;
            var split = new SplitContainer { Dock = DockStyle.Fill, Size = new Size(900, 470), SplitterDistance = 280 };
            split.Panel1.Controls.Add(_chats);
            split.Panel1.Controls.Add(_archived);
            split.Panel1.Controls.Add(_search);
            split.Panel2.Controls.Add(_preview);
            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6)
            };
            var close = new Button { Text = "Close", AutoSize = true, DialogResult = DialogResult.Cancel };
            buttons.Controls.AddRange(new Control[] { close, _continue, _older });
            Controls.Add(split);
            Controls.Add(buttons);
            Controls.Add(_status);
            CancelButton = close;

            Shown += async (_, _) => await RunAsync(async () =>
            {
                _status.Text = "Reading the local Codex Desktop chat list…";
                await _history.StartAsync(_lifetime.Token);
                await LoadChatsAsync();
            });
            _archived.CheckedChanged += async (_, _) => await RunAsync(LoadChatsAsync);
            _search.TextChanged += (_, _) => FilterChats();
            _chats.SelectedIndexChanged += async (_, _) =>
            {
                if (!_filtering && _chats.SelectedItem is DesktopChat chat)
                    await RunAsync(() => ReadChatAsync(chat));
            };
            _older.Click += async (_, _) => await RunAsync(async () =>
            {
                await PrependPageAsync();
                DisplayMessages();
            });
            _continue.Click += async (_, _) => await RunAsync(ContinueAsync);
        }

        private async Task RunAsync(Func<Task> action)
        {
            if (_busy) return;
            _busy = true;
            _continue.Enabled = _older.Enabled = _chats.Enabled = _archived.Enabled = _search.Enabled = false;
            try { await action(); }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception error)
            {
                if (!IsDisposed) _status.Text = error.Message;
            }
            finally
            {
                _busy = false;
                if (!IsDisposed)
                {
                    _chats.Enabled = _archived.Enabled = _search.Enabled = true;
                    _continue.Enabled = _readChat != null;
                    _older.Enabled = _readChat != null && !string.IsNullOrEmpty(_cursor);
                }
            }
        }

        private async Task LoadChatsAsync()
        {
            _status.Text = "Finding chats for this project…";
            var listed = await _history.ListAsync(false, _lifetime.Token);
            if (_archived.Checked) listed.AddRange(await _history.ListAsync(true, _lifetime.Token));
            _listed = listed.OrderByDescending(chat => chat.UpdatedUtc).ToList();
            FilterChats();
        }

        private void FilterChats()
        {
            _filtering = true;
            try
            {
                string filter = _search.Text.Trim();
                _chats.BeginUpdate();
                try
                {
                    _chats.Items.Clear();
                    _chats.Items.AddRange(_listed.Where(chat => chat.Title.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray());
                }
                finally { _chats.EndUpdate(); }
                _readChat = null;
                _preview.Clear();
                _older.Enabled = _continue.Enabled = false;
                _status.Text = _chats.Items.Count == 0 ? "No matching Codex Desktop chats in this project." :
                    "Select a chat to read its saved history.";
            }
            finally { _filtering = false; }
        }

        private async Task ReadChatAsync(DesktopChat chat)
        {
            _status.Text = "Reading saved messages…";
            _preview.Clear();
            _readChat = null;
            var page = await _history.ReadPageAsync(chat, null, _lifetime.Token);
            _messages = page.Messages;
            _cursor = page.NextCursor;
            _readChat = chat;
            DisplayMessages(scrollToLatest: true);
        }

        private async Task PrependPageAsync()
        {
            string requested = _cursor;
            var page = await _history.ReadPageAsync(_readChat, requested, _lifetime.Token);
            if (string.Equals(requested, page.NextCursor, StringComparison.Ordinal))
                throw new InvalidOperationException("Codex returned the same history page twice.");
            _messages.InsertRange(0, page.Messages);
            _cursor = page.NextCursor;
        }

        private void DisplayMessages(bool scrollToLatest = false)
        {
            _preview.Text = string.Join("\r\n\r\n", _messages.Select(message =>
                (message.Role == "user" ? "You" : "Codex") + "\r\n" + message.Text));
            _preview.SelectionStart = scrollToLatest ? _preview.TextLength : 0;
            _preview.ScrollToCaret();
            _status.Text = $"{_messages.Count} saved messages" + (string.IsNullOrEmpty(_cursor) ? "" : " · Earlier messages available");
        }

        private async Task ContinueAsync()
        {
            _status.Text = "Preparing the original conversation…";
            var verified = await _history.VerifyAsync(_readChat, _lifetime.Token);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            while (!string.IsNullOrEmpty(_cursor))
            {
                if (!cursors.Add(_cursor)) throw new InvalidOperationException("Codex repeated an older history page.");
                await PrependPageAsync();
            }
            SelectedChat = verified;
            SelectedMessages = _messages.DistinctBy(message => message.Id).ToArray();
            DialogResult = DialogResult.OK;
            Close();
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _lifetime.Cancel();
            base.OnFormClosed(e);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _lifetime.Dispose();
            base.Dispose(disposing);
        }
    }
}
