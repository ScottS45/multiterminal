using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows.Forms;
using MultiTerminal.Controls;
using MultiTerminal.Services;
using MultiTerminal.Terminal;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private bool _nativeCommandPanelOpen;

        private async Task OpenNativeCommandsAsync(JsonElement request, string text, string draft)
        {
            if (_session.Provider != "codex" || String(request, "provider", _session.Provider) != "codex")
                throw new InvalidOperationException("The native command menu is available in Codex conversations.");
            if (_nativeCommandPanelOpen || _goalCommandRunning || IsWorking)
                throw new InvalidOperationException("Open the full Codex menu when the conversation is idle. Goal and status controls are available in the composer.");
            if (!Directory.Exists(_session.WorkingDirectory)) throw new DirectoryNotFoundException("The project folder is unavailable.");

            _nativeCommandPanelOpen = true;
            try
            {
                if (_desktopSettingsRead != null) await _desktopSettingsRead;
                if (_desktopSettingsToRestore != null)
                    throw new InvalidOperationException("Close and reopen this conversation before using the native menu. Codex did not confirm restoration of the configured settings.");
                EnsureOwnership();
                _stopRequested = false;
                _userRequestedCompaction = false;
                if (string.IsNullOrEmpty(_session.ThreadId)) ApplyConversationSelection(request);
                await EnsureCodexThreadReadyAsync(openingNativeMenu: true);
                if (!_threadReady || _codex?.NativeEndpoint == null || !Guid.TryParse(_session.ThreadId, out var nativeThread))
                    throw new InvalidOperationException("Could not connect the native commands to this conversation.");
                if (IsWorking) throw new InvalidOperationException("Codex resumed work while the native menu was opening. Try again after the turn finishes.");
                // Naming an empty thread checkpoints its rollout without sending a message or starting a turn.
                if (_session.Messages.Count == 0)
                    await _codex.RequestAsync("thread/name/set", new { threadId = _session.ThreadId, name = _session.Title });

                const string tokenVariable = "MULTITERMINAL_NATIVE_MENU_TOKEN";
                string binary = SettingsService.Default.GetCodexBinaryPath();
                if (string.IsNullOrWhiteSpace(binary)) binary = CodexConversationClient.FindExecutable("codex.exe");
                var launch = new NativeTerminalLaunch(binary, new[] { "--remote", _codex.NativeEndpoint.AbsoluteUri,
                    "--remote-auth-token-env", tokenVariable, "resume", nativeThread.ToString("D") });

                using var window = new Form { Text = "Codex commands", StartPosition = FormStartPosition.CenterParent,
                    Size = new Size(960, 600), MinimumSize = new Size(620, 340), ShowInTaskbar = false };
                var terminal = new TerminalControl { Dock = DockStyle.Fill };
                terminal.SetTheme(ActiveTheme);
                window.Controls.Add(terminal);
                var hint = new Label { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 8, 10, 8),
                    Text = "Type / for all commands. Close this window to return to Conversation." };
                window.Controls.Add(hint);
                terminal.ProcessExited += (_, _) => window.Close();

                // Wait for the TUI's input mode before filling its composer. Never submit a command from this bridge.
                terminal.Ready += (_, _) => FillNativeDraft(terminal, draft);
                window.Shown += (_, _) => terminal.Start(workingDirectory: _session.WorkingDirectory,
                    nativeLaunch: launch, launchEnvironment: new Dictionary<string, string>
                    {
                        [tokenVariable] = _codex.NativeToken, ["TERM"] = "xterm-256color", ["COLORTERM"] = "truecolor"
                    });
                Post("conversationCommandResult", new { text, title = "Codex commands", summary = "Opened the native command menu for this thread.", threadReady = true });
                window.ShowDialog(FindForm());
            }
            finally
            {
                _nativeCommandPanelOpen = false;
            }
        }

        private async Task VerifyNativeMenuTurnAsync(string turnId)
        {
            try { EnsureAssignedTaskReady(startingGoal: true); }
            catch (InvalidOperationException error)
            {
                Post("error", new { message = error.Message });
                try { await _codex.InterruptAsync(_session.ThreadId, turnId); }
                catch (Exception interruptError) when (interruptError is InvalidOperationException or IOException or TimeoutException or System.Net.WebSockets.WebSocketException or OperationCanceledException)
                {
                    Post("error", new { message = "Codex could not confirm the stop: " + interruptError.Message });
                }
            }
        }

        private static void FillNativeDraft(TerminalControl terminal, string draft)
        {
            var process = terminal.ConPty;
            if (process == null) return;
            string tail = "";
            Action<byte[]> receive = null;
            receive = bytes =>
            {
                // The terminal emits the bracketed-paste mode sequence after it has entered raw input mode.
                string output = tail + Encoding.UTF8.GetString(bytes);
                if (!output.Contains("\u001b[?2004h", StringComparison.Ordinal))
                {
                    tail = output[^Math.Min(8, output.Length)..];
                    return;
                }
                process.DataReceived -= receive;
                process.Write(draft);
            };
            process.DataReceived += receive;
        }
    }
}
