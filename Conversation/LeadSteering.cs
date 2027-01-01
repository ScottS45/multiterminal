using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private bool _steering;

        private bool CanSteerLead => !_stopRequested && _working && _turnId != null &&
            (_session.Provider == AntigravityProvider
                ? _antigravity != null && _antigravity.SupportsSteering && _antigravity.HasActivePrompt && _antigravity.SessionId != null && _antigravity.SessionId == _session.ThreadId
                : _session.Provider == "codex" && _codex != null);

        private async Task<bool> SteerLeadAsync(JsonElement request)
        {
            EnsureAttachmentsReady();
            if (_steering) throw new InvalidOperationException("A steering instruction is already being sent.");
            if (_stopRequested) throw new InvalidOperationException("Wait for the stop to finish before sending another instruction.");
            if (!CanSteerLead) throw new InvalidOperationException("The lead has no steerable active turn. Wait for it to start, or send your message after it finishes.");
            string text = String(request, "text", "").Trim();
            var images = new List<ConversationAttachment>();
            if (request.TryGetProperty("attachments", out var selected))
                foreach (var id in selected.EnumerateArray())
                {
                    if (!_draftAttachments.TryGetValue(id.GetString() ?? "", out var image) || !_store.OwnsAttachment(image)) throw new InvalidOperationException("An attachment is unavailable. Attach it again.");
                    images.Add(image);
                }
            if (text.Length == 0 && images.Count == 0) return false;
            var input = new List<object>();
            if (text.Length > 0) input.Add(new { type = "text", text });
            foreach (var attachment in images) input.Add(CodexConversationClient.AttachmentInput(attachment));
            string expectedTurn = _turnId;
            _steering = true;
            bool recorded = false;
            try
            {
                if (_session.Provider == AntigravityProvider)
                {
                    // ACP prompt responses finish with the turn; a flushed request is only a submission, not provider confirmation.
                    var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var response = _antigravity.SteerAsync(_session.ThreadId, text, images, () => sent.TrySetResult());
                    if (await Task.WhenAny(sent.Task, response) == response && !sent.Task.IsCompleted)
                        await response;
                    await sent.Task;
                    RecordSteeringSubmission(text, images);
                    recorded = true;
                    await response;
                    Post("steerResult", new { accepted = true, text = "Provider completed the guidance request" });
                }
                else
                {
                    await _codex.RequestAsync("turn/steer", new { threadId = _session.ThreadId, expectedTurnId = expectedTurn, input });
                    RecordSteeringSubmission(text, images);
                    Post("steerResult", new { accepted = true, text = "Guidance received by the provider" });
                }
                return true;
            }
            catch (Exception error)
            {
                string detail = recorded ? "The submitted guidance was not confirmed by Antigravity: " + error.Message + ". Check the conversation before retrying." : error.Message;
                if (recorded)
                {
                    var notice = new ConversationMessage { Role = "system", Text = detail };
                    _session.Messages.Add(notice);
                    _dirty = true;
                    SaveIfDirty();
                    Post("message", MessageData(notice));
                }
                Post("steerResult", new { accepted = false, text = detail });
                return false;
            }
            finally { _steering = false; }
        }

        private void RecordSteeringSubmission(string text, List<ConversationAttachment> images)
        {
            var user = new ConversationMessage { Role = "user", Text = text, Attachments = images };
            _session.Messages.Add(user);
            foreach (var image in images) _draftAttachments.Remove(image.Id);
            _dirty = true;
            SaveIfDirty();
            Post("message", MessageData(user));
            Post("accepted", new { steered = true, messageId = user.Id, text, attachmentIds = images.ConvertAll(attachment => attachment.Id) });
        }
    }
}
