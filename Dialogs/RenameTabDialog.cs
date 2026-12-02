using System;
using System.Drawing;
using System.Windows.Forms;
using MultiTerminal.Terminal;

namespace MultiTerminal.Dialogs
{
    /// <summary>
    /// Simple dialog for renaming terminal tabs.
    /// </summary>
    public class RenameTabDialog : Form
    {
        // Child controls; added to Controls collection and auto-disposed by base Form.Dispose().
#pragma warning disable CA2213
        private TextBox _textBox;
        private Button _okButton;
        private Button _cancelButton;
#pragma warning restore CA2213

        /// <summary>
        /// Gets the new name entered by the user.
        /// </summary>
        public string NewName => _textBox.Text.Trim();

        public RenameTabDialog(string currentName) : this(currentName, TerminalTheme.Light) { }

        internal RenameTabDialog(string currentName, TerminalTheme theme, string title = "Rename Tab",
            string prompt = "Enter new tab name:", int maxLength = 32767)
        {
            BackColor = theme.ToolbarBackground;
            ForeColor = theme.ToolbarForeground;
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            Size = new Size(350, 130);
            MaximizeBox = false;
            MinimizeBox = false;
            ShowInTaskbar = false;

            var label = new Label
            {
                Text = prompt,
                Location = new Point(12, 15),
                AutoSize = true
            };
            Controls.Add(label);

            _textBox = new TextBox
            {
                Text = currentName,
                MaxLength = maxLength,
                BackColor = theme.Background,
                ForeColor = theme.Foreground,
                Location = new Point(12, 35),
                Size = new Size(310, 23),
                SelectionStart = 0,
                SelectionLength = currentName?.Length ?? 0
            };
            Controls.Add(_textBox);

            _okButton = new Button
            {
                Text = "OK",
                BackColor = theme.Background,
                ForeColor = theme.Foreground,
                FlatStyle = FlatStyle.Flat,
                DialogResult = DialogResult.OK,
                Location = new Point(166, 65),
                Size = new Size(75, 23)
            };
            Controls.Add(_okButton);

            _cancelButton = new Button
            {
                Text = "Cancel",
                BackColor = theme.Background,
                ForeColor = theme.Foreground,
                FlatStyle = FlatStyle.Flat,
                DialogResult = DialogResult.Cancel,
                Location = new Point(247, 65),
                Size = new Size(75, 23)
            };
            Controls.Add(_cancelButton);

            AcceptButton = _okButton;
            CancelButton = _cancelButton;
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            _textBox.Focus();
            _textBox.SelectAll();
        }
    }
}
