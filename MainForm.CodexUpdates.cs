using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using MultiTerminal.Services;

namespace MultiTerminal
{
    public partial class MainForm
    {
        private const string CliStatusKey = "CodexCliUpdateStatus";
        private CodexCliStatus _cliStatus = new("unchecked");
        private bool _cliUpdatePromptOpen;

        private async Task InitializeCodexCliStatusAsync()
        {
            var stored = _settings.Get(CliStatusKey);
            if (!string.IsNullOrWhiteSpace(stored))
            {
                try
                {
                    var remembered = JsonSerializer.Deserialize<CodexCliStatus>(stored);
                    if (remembered?.CheckedAt != null && remembered.BinarySetting == CliBinarySetting())
                        _cliStatus = remembered;
                }
                catch (JsonException) { }
            }

            // Only the release feed is cached. The executable can change in place.
            if (!IsDisposed && !Disposing) await CheckCodexCliAsync();
        }

        private string CliBinarySetting() => _settings.GetCodexBinaryPath() ?? "";

        private void PublishCliStatus(CodexCliStatus status)
        {
            _cliStatus = status;
            if (IsDisposed || Disposing) return;
            _dashboardHeader?.SetCliStatus(status);
            if (_dockPanel == null) return;
            foreach (var view in _dockPanel.Contents.OfType<Conversation.ConversationDocument>())
                view.SetCliStatus(status);
        }

        private async Task CheckCodexCliAsync(bool manual = false)
        {
            if (_cliStatus.Busy || _cliUpdatePromptOpen || IsDisposed || Disposing) return;
            string setting = CliBinarySetting();
            var previous = _cliStatus;
            bool reuseRelease = !manual && previous.CanReuseRelease(setting, DateTimeOffset.UtcNow);
            PublishCliStatus(new("checking", setting));
            string installed = null, latest = null;
            try
            {
                string binary = CodexCliUpdates.ResolveBinary(setting);
                if (binary != null) installed = await CodexCliUpdates.ReadInstalledVersionAsync(binary);
                if (reuseRelease) latest = previous.Latest;
                else if (installed != null) latest = await CodexCliUpdates.ReadLatestVersionAsync();
            }
            catch (Exception error) { _debugLogService?.Warning("Codex CLI update", error.Message); }
            if (IsDisposed || Disposing) return;
            if (setting != CliBinarySetting()) { PublishCliStatus(new("unchecked")); return; }
            var status = CodexCliStatus.FromCheck(setting, installed, latest, reuseRelease ? previous.CheckedAt.Value : DateTimeOffset.UtcNow);
            RememberCliStatus(status);
        }

        private void RememberCliStatus(CodexCliStatus status)
        {
            PublishCliStatus(status);
            _settings.Set(CliStatusKey, JsonSerializer.Serialize(status));
        }

        // The badge uses the same confirmation and updater from the dashboard and Conversation mode.
        private async Task ActivateCodexCliStatusAsync()
        {
            if (_cliStatus.Busy || _cliUpdatePromptOpen) return;
            await CheckCodexCliAsync(manual: _cliStatus.Kind != "available");
            if (IsDisposed || Disposing || _cliUpdatePromptOpen || _cliStatus.Kind != "available" ||
                _cliStatus.BinarySetting != CliBinarySetting()) return;

            var status = _cliStatus;
            string binary = CodexCliUpdates.ResolveBinary(status.BinarySetting);
            if (binary == null)
            {
                await CheckCodexCliAsync(manual: true);
                return;
            }

            _cliUpdatePromptOpen = true;
            try
            {
                var update = new TaskDialogButton("Update now");
                var prompt = new TaskDialogPage
                {
                    Caption = "Codex CLI update",
                    Heading = $"Update Codex CLI to {status.Latest}?",
                    Text = $"Installed version {status.Installed}. MultiTerminal will run the Codex updater.",
                    Buttons = { update, TaskDialogButton.Cancel },
                    DefaultButton = TaskDialogButton.Cancel
                };
                if (TaskDialog.ShowDialog(this, prompt) != update || status.BinarySetting != CliBinarySetting()) return;

                // Updating a binary used by a live CLI can fail or leave its sessions without their resources.
                if (CodexCliUpdates.BinaryIsInUse(binary))
                {
                    MessageBox.Show(this, "Close the sessions using this Codex CLI and try Update now again.",
                        "Codex CLI is in use", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }

                using var console = new Dialogs.CodexCliUpdateDialog();
                console.Shown += async (_, _) => await RunCodexCliUpdateAsync(console, status, binary);
                console.ShowDialog(this);
            }
            catch (Exception error)
            {
                _debugLogService?.Warning("Codex CLI update", error.Message);
                if (IsDisposed || Disposing) return;
                PublishCliStatus(status.BinarySetting == CliBinarySetting() ? status : new("unchecked"));
                MessageBox.Show(this, "MultiTerminal could not run or verify the Codex CLI update.",
                    "Codex CLI update incomplete", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { _cliUpdatePromptOpen = false; }
        }

        private async Task RunCodexCliUpdateAsync(Dialogs.CodexCliUpdateDialog console, CodexCliStatus status, string binary)
        {
            try
            {
                PublishCliStatus(status with { Kind = "updating" });
                console.AppendLine($"Installed version {status.Installed}. Requested version {status.Latest}.");
                console.AppendLine($"> \"{binary}\" update");
                int exitCode = await CodexCliUpdates.UpdateAsync(binary, new Progress<string>(console.AppendLine));
                console.AppendLine($"Updater exit code {exitCode}.");
                console.AppendLine($"> \"{binary}\" --version");
                string installed = await CodexCliUpdates.ReadInstalledVersionAsync(binary);

                // An installer exit code alone cannot confirm which version MultiTerminal will launch.
                if (status.BinarySetting != CliBinarySetting())
                {
                    PublishCliStatus(new("unchecked"));
                    console.Finish("The configured CLI changed during the update.");
                    return;
                }
                var verified = CodexCliStatus.FromCheck(status.BinarySetting, installed, status.Latest, DateTimeOffset.UtcNow);
                RememberCliStatus(verified);
                console.AppendLine(installed == null ? "The CLI did not report a version." : $"codex-cli {installed}");
                console.Finish(exitCode == 0 && verified.Kind == "current"
                    ? $"Update complete. Codex CLI {installed} is installed."
                    : "Update incomplete. Review the command output above.");
            }
            catch (Exception error)
            {
                _debugLogService?.Warning("Codex CLI update", error.Message);
                PublishCliStatus(status.BinarySetting == CliBinarySetting() ? status : new("unchecked"));
                console.AppendLine(error.Message);
                console.Finish("Update incomplete.");
            }
        }
    }
}
