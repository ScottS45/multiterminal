using System;
using System.Diagnostics;
using System.Globalization;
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
                        PublishCliStatus(remembered);
                }
                catch (JsonException) { }
            }

            // Startup checks share the daily throttle, while the visible status can check on demand.
            await Task.Delay(TimeSpan.FromSeconds(12));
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
            if (_cliStatus.Busy || IsDisposed || Disposing) return;
            string setting = CliBinarySetting();
            if (!manual && setting == _cliStatus.BinarySetting && !CodexCliUpdates.CheckIsDue(
                _cliStatus.CheckedAt?.ToString("O", CultureInfo.InvariantCulture), DateTimeOffset.UtcNow)) return;
            PublishCliStatus(new("checking", setting));
            string installed = null, latest = null;
            try
            {
                string binary = CodexCliUpdates.ResolveBinary(setting);
                if (binary != null) installed = await CodexCliUpdates.ReadInstalledVersionAsync(binary);
                if (installed != null) latest = await CodexCliUpdates.ReadLatestVersionAsync();
            }
            catch (Exception error) { _debugLogService?.Warning("Codex CLI update", error.Message); }
            if (IsDisposed || Disposing) return;
            if (setting != CliBinarySetting()) { PublishCliStatus(new("unchecked")); return; }
            var status = CodexCliStatus.FromCheck(setting, installed, latest, DateTimeOffset.UtcNow);
            PublishCliStatus(status);
            _settings.Set(CliStatusKey, JsonSerializer.Serialize(status));
        }

        private async Task ActivateCodexCliStatusAsync()
        {
            if (_cliStatus.Busy || _cliUpdatePromptOpen) return;
            var status = _cliStatus;
            if (status.Kind != "available" || status.BinarySetting != CliBinarySetting())
            {
                await CheckCodexCliAsync(manual: true);
                return;
            }

            _cliUpdatePromptOpen = true;
            try
            {
                string binary = CodexCliUpdates.ResolveBinary(status.BinarySetting);
                if (binary == null) { await CheckCodexCliAsync(manual: true); return; }
                bool desktop = CodexCliUpdates.IsDesktopBinary(binary);
                bool canRunUpdater = !desktop && !CodexCliUpdates.BinaryIsInUse(binary);
                string action = desktop
                    ? "Your CLI comes with Codex Desktop. Open the official update instructions?"
                    : canRunUpdater ? "Run the Codex updater now?" : "This CLI is currently in use. Open the official update instructions?";
                if (MessageBox.Show(this, $"Codex CLI {status.Latest} is available. Your installed CLI is {status.Installed}.\r\n\r\n{action}",
                    "Codex CLI update", MessageBoxButtons.YesNo, MessageBoxIcon.Information,
                    MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;

                if (canRunUpdater && !CodexCliUpdates.BinaryIsInUse(binary))
                {
                    PublishCliStatus(status with { Kind = "updating" });
                    bool updated = await CodexCliUpdates.UpdateAsync(binary);
                    PublishCliStatus(status);
                    if (updated) { await CheckCodexCliAsync(manual: true); return; }
                }

                using var help = Process.Start(new ProcessStartInfo(CodexCliUpdates.Instructions) { UseShellExecute = true });
            }
            catch (Exception error)
            {
                PublishCliStatus(status);
                _debugLogService?.Warning("Codex CLI update", error.Message);
            }
            finally { _cliUpdatePromptOpen = false; }
        }
    }
}
