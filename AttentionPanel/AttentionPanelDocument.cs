using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal.AttentionPanel
{
    /// <summary>Cross-project view of existing conversation and native helper state.</summary>
    internal sealed class AttentionPanelDocument : DockContent
    {
        private readonly ListView _list = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false,
            BackColor = Color.FromArgb(30, 30, 30), ForeColor = Color.White };
        internal event Action<ConversationDocument, string> ActivateRequested;

        internal AttentionPanelDocument()
        {
            Text = TabText = "Attention";
            HideOnClose = true;
            DockAreas = DockAreas.DockLeft | DockAreas.DockRight | DockAreas.DockBottom | DockAreas.Float | DockAreas.Document;
            _list.Columns.Add("Project / conversation", 220);
            _list.Columns.Add("State", 160);
            _list.Columns.Add("Model / effort", 190);
            _list.Columns.Add("Task / assignment", 280);
            _list.DoubleClick += (_, _) => ActivateSelected();
            _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) { ActivateSelected(); e.Handled = true; } };
            Controls.Add(_list);
        }

        internal void UpdateConversations(IEnumerable<ConversationDocument> conversations)
        {
            var selected = _list.SelectedItems.Count == 1 && _list.SelectedItems[0].Tag is ValueTuple<ConversationDocument, string> previous
                ? previous : default;
            var entries = conversations.Where(view => !view.IsDisposed)
                .Select(view => (View: view, Rows: view.GetAttentionRows()))
                .OrderBy(entry => entry.Rows.Min(row => row.Priority)).ToArray();
            _list.BeginUpdate();
            try
            {
                _list.Items.Clear();
                _list.Groups.Clear();
                foreach (var entry in entries)
                {
                    var lead = entry.Rows[0];
                    var group = new ListViewGroup((lead.Project ?? "Project") + " — " + (lead.Name ?? "Conversation"));
                    _list.Groups.Add(group);
                    foreach (var row in entry.Rows.OrderBy(item => item.Priority).ThenBy(item => item.HelperId == null ? 0 : 1))
                    {
                        var item = new ListViewItem((row.HelperId == null ? "Lead: " : "    Helper: ") + (row.Name ?? "Unnamed"), group);
                        item.SubItems.Add(row.Status ?? "Unknown");
                        item.SubItems.Add(string.Join(" / ", new[] { row.Model, row.Effort }.Where(value => !string.IsNullOrWhiteSpace(value))));
                        item.SubItems.Add(row.Assignment ?? "");
                        item.Tag = (entry.View, row.HelperId);
                        if (row.Priority == 0) { item.BackColor = Color.FromArgb(255, 238, 190); item.ForeColor = Color.Black; }
                        _list.Items.Add(item);
                        if (ReferenceEquals(selected.Item1, entry.View) && selected.Item2 == row.HelperId) item.Selected = true;
                    }
                }
            }
            finally { _list.EndUpdate(); }
        }

        internal void ApplyTheme(bool dark)
        {
            _list.BackColor = dark ? Color.FromArgb(30, 30, 30) : SystemColors.Window;
            _list.ForeColor = dark ? Color.White : SystemColors.WindowText;
        }

        private void ActivateSelected()
        {
            if (_list.SelectedItems.Count != 1 || _list.SelectedItems[0].Tag is not ValueTuple<ConversationDocument, string> target) return;
            ActivateRequested?.Invoke(target.Item1, target.Item2);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _list.Dispose();
            base.Dispose(disposing);
        }
    }
}
