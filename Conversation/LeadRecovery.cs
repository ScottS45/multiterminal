using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private bool _checkpointBusy;

        private async Task StopFallbackAsync()
        {
            await Task.Delay(8000);
            if (_disposing || !_stopRequested || !_working) return;
            if (HelpersActive)
            {
                Post("error", new { message = "Lead stop is unconfirmed; active helpers were left running." });
                return;
            }
            var client = _codex;
            if (client != null && !client.TerminateOwnedProcess())
            {
                SetStatus("Stop could not be confirmed");
                Post("error", new { message = "The owned Codex process did not confirm termination. Its agents may still be working." });
                return;
            }
            _codex = null;
            client?.Dispose();
            _claude?.Dispose(); _claude = null;
            DisconnectAntigravity();
            _threadReady = false; _turnId = null; _working = false;
            foreach (string id in _helpers.Keys.ToArray()) SetHelperStatus(id, "stopped");
            _approvals.Clear();
            _questionResponsesSent.Clear();
            Post("approvalsCleared", new { });
            _dirty = true;
            SaveIfDirty();
            if (_identity != null) _finishedTurnSucceeded = false;
            SetStatus("Stopped - session transport closed; send to reconnect");
            if (_session.AutoCheckpoint) _ = SaveLocalCheckpointAsync();
        }

        private async Task SaveLocalCheckpointAsync()
        {
            if (_checkpointBusy || _disposing) return;
            _checkpointBusy = true;
            try
            {
                _store.Save(_session);
                string conversation = Path.Combine(_store.Root, _session.Id + ".json");
                string hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(conversation))).ToLowerInvariant();
                string folder = Path.Combine(CodexEdition.LocalRoot, "Recovery", _session.Id);
                Directory.CreateDirectory(folder);
                string input = Path.Combine(folder, "checkpoint-input.json");
                File.WriteAllText(input, JsonSerializer.Serialize(new
                {
                    objective = "Recover conversation " + _session.Id + " in " + _project.Name,
                    progress = "Mechanical state capture, not verified source facts. Messages: " + _session.Messages.Count + "; latest assistant ID: " + (_session.Messages.LastOrDefault(message => message.Role == "assistant")?.Id ?? "none"),
                    decisions = "Preserve existing project preflight and approvals. Full authoritative conversation/native session references are in evidence.",
                    rejected = "No model-generated checkpoint summary was requested. This is mechanical local recovery, not independent verification.",
                    pending = "State: " + _status + "; pending approvals: " + _approvals.Count + "; helpers: " + _helpers.Count,
                    next_steps = "Resume the existing native session, verify current source and approvals, then read the latest user message in the linked conversation. No generated summary or duplicate chat text is stored here.",
                    evidence = "Project: " + _project.Id + "; conversation: " + conversation + "; SHA256: " + hash + "; native thread: " + _session.ThreadId + "; task: " + _session.TaskId
                }));
                // Content-addressed revisions are local and require no external runtime.
                byte[] checkpoint = File.ReadAllBytes(input);
                string revision = Convert.ToHexString(SHA256.HashData(checkpoint)).ToLowerInvariant();
                string revisions = Path.Combine(folder, "revisions");
                Directory.CreateDirectory(revisions);
                string revisionFile = Path.Combine(revisions, revision + ".json");
                if (!File.Exists(revisionFile)) File.WriteAllBytes(revisionFile, checkpoint);
                string receipt = JsonSerializer.Serialize(new { saved = true, format = "multiterminal-recovery-v1", revision, path = revisionFile, conversation, conversationSha256 = hash, savedAtUtc = DateTime.UtcNow });
                string temporary = Path.Combine(folder, "checkpoint-receipt.tmp");
                File.WriteAllText(temporary, receipt);
                File.Move(temporary, Path.Combine(folder, "checkpoint-receipt.json"), true);
                Post("checkpointResult", new { saved = true, path = folder, text = "Checkpoint saved locally - no model tokens" });
            }
            catch (Exception error) { Post("checkpointResult", new { saved = false, text = error.Message }); }
            finally { _checkpointBusy = false; }
        }
    }
}
