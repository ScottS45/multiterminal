using System;
using System.Drawing;
using System.Windows.Forms;

namespace MultiTerminal.Dialogs
{
    // Keep output selectable after completion and keep the dialog open while the updater owns the CLI.
    internal sealed class CodexCliUpdateDialog : Form
    {
        private readonly Font _consoleFont = new(FontFamily.GenericMonospace, 10);
        private readonly TextBox _output = new()
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, WordWrap = false, ScrollBars = ScrollBars.Both,
            BackColor = Color.FromArgb(24, 24, 24), ForeColor = Color.FromArgb(232, 232, 232)
        };
        private readonly Button _close = new() { Text = "Close", AutoSize = true, Enabled = false };
        private bool _finished;

        internal CodexCliUpdateDialog()
        {
            Text = "Codex CLI update";
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(820, 480);
            MinimumSize = new Size(500, 300);
            ShowInTaskbar = false;
            _output.Font = _consoleFont;
            _output.AccessibleName = "Codex CLI update output";

            var buttons = new FlowLayoutPanel
            {
                Dock = DockStyle.Bottom, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6)
            };
            var copy = new Button { Text = "Copy output", AutoSize = true };
            copy.Click += (_, _) =>
            {
                if (_output.TextLength > 0) Clipboard.SetText(_output.Text);
            };
            _close.Click += (_, _) => Close();
            buttons.Controls.Add(_close);
            buttons.Controls.Add(copy);
            Controls.Add(_output);
            Controls.Add(buttons);
            CancelButton = _close;
        }

        internal void AppendLine(string line)
        {
            if (IsDisposed) return;
            _output.AppendText(line + Environment.NewLine);
            _output.ScrollToCaret();
        }

        internal void Finish(string result)
        {
            AppendLine("");
            AppendLine(result);
            _finished = true;
            _close.Enabled = true;
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            base.OnFormClosing(e);
            if (!_finished && e.CloseReason == CloseReason.UserClosing) e.Cancel = true;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _output.Dispose();
                _close.Dispose();
            }
            base.Dispose(disposing);
            if (disposing) _consoleFont.Dispose();
        }
    }
}
