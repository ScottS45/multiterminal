using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private bool _steering;

        private async Task SteerLeadAsync(JsonElement request)
        {
            EnsureAttachmentsReady();
            if (_steering) throw new InvalidOperationException("A steering instruction is already being sent.");
            if (_stopRequested) throw new InvalidOperationException("Wait for the stop to finish before sending another instruction.");
            if (!_working || _codex == null || _turnId == null) throw new InvalidOperationException("The lead has no steerable Codex turn. Wait for it to start, or send your message after it finishes.");
            string text = String(request, "text", "").Trim();
            var images = new List<ConversationAttachment>();
            if (request.TryGetProperty("attachments", out var selected))
                foreach (var id in selected.EnumerateArray())
                {
                    if (!_draftAttachments.TryGetValue(id.GetString() ?? "", out var image) || !_store.OwnsAttachment(image)) throw new InvalidOperationException("An attachment is unavailable. Attach it again.");
                    images.Add(image);
                }
            if (text.Length == 0 && images.Count == 0) return;
            var input = new List<object>();
            if (text.Length > 0) input.Add(new { type = "text", text });
            foreach (var attachment in images) input.Add(CodexConversationClient.AttachmentInput(attachment));
            string expectedTurn = _turnId;
            _steering = true;
            try
            {
                await _codex.RequestAsync("turn/steer", new { threadId = _session.ThreadId, expectedTurnId = expectedTurn, input });
                var user = new ConversationMessage { Role = "user", Text = text, Attachments = images };
                _session.Messages.Add(user);
                foreach (var image in images) _draftAttachments.Remove(image.Id);
                _dirty = true;
                SaveIfDirty();
                Post("message", MessageData(user));
                Post("accepted", new { steered = true, messageId = user.Id, text, attachmentIds = images.ConvertAll(attachment => attachment.Id) });
                Post("steerResult", new { accepted = true, text = "Steering accepted for the active turn" });
            }
            catch (Exception error) { Post("steerResult", new { accepted = false, text = error.Message }); }
            finally { _steering = false; }
        }
    }
}
