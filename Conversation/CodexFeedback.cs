using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    internal sealed class CodexFeedbackHandoff
    {
        internal static IReadOnlyDictionary<string, string[]> Reasons { get; } = new Dictionary<string, string[]>
        {
            ["up"] = new[] { "Completed the task correctly", "Followed my instructions", "Verified the result", "Explained the result clearly", "Worked efficiently" },
            ["down"] = new[] { "Incorrect result", "Missed my instructions", "Left the task incomplete", "Verification was missing or incorrect", "Unclear or inefficient" }
        };

        private string _turnId;
        private ConversationMessage _candidate;
        private bool _explicitFinal;
        private bool _completed;

        internal void Start(string turnId)
        {
            _turnId = turnId;
            _candidate = null;
            _explicitFinal = false;
            _completed = false;
        }

        // If an older model omits the phase, its last reply can serve as the handoff unless it is explicitly nonfinal.
        internal void Observe(string turnId, ConversationMessage message, string phase)
        {
            if (_turnId == null || _turnId != turnId || _completed || string.IsNullOrWhiteSpace(message.Text)) return;
            if (phase == "final_answer" || (phase == null && !_explicitFinal))
            {
                _candidate = message;
                _explicitFinal = phase == "final_answer";
            }
            else if (!_explicitFinal) _candidate = null;
        }

        internal void Complete(string turnId, bool succeeded)
        {
            if (_turnId == null || _turnId != turnId) return;
            if (succeeded) _completed = true;
            else Start(null);
        }

        internal ConversationMessage TakeIfIdle(bool busy)
        {
            if (busy || !_completed || _candidate == null) return null;
            var message = _candidate;
            message.FeedbackTurnId = _turnId;
            Start(null);
            return message;
        }

        // Only the fixed choices for this vote may reach the feedback endpoint.
        private static string ReadReason(string vote, JsonElement reasons)
        {
            if (reasons.ValueKind == JsonValueKind.Undefined) return null;
            var available = Reasons[vote];
            if (reasons.ValueKind != JsonValueKind.Array || reasons.GetArrayLength() > available.Length)
                throw new ArgumentException("Invalid feedback reasons.");

            var selected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in reasons.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || !available.Contains(item.GetString()) || !selected.Add(item.GetString()))
                    throw new ArgumentException("Choose reasons from the list for this rating.");
            }
            return selected.Count == 0 ? null : string.Join("; ", available.Where(selected.Contains));
        }

        // Codex adds correlation metadata. Disabling logs and omitting file arguments excludes transcript and diagnostic attachments.
        internal static async Task UploadAsync(Func<string, object, Task<JsonElement>> request, string threadId, string turnId, string vote, JsonElement reasons = default)
        {
            string classification = vote switch
            {
                "up" => "good_result",
                "down" => "bad_result",
                _ => throw new ArgumentException("Invalid response rating.")
            };
            if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
                throw new InvalidOperationException("No completed Codex turn is available to rate.");

            var parameters = new Dictionary<string, object>
            {
                ["classification"] = classification,
                ["threadId"] = threadId,
                ["includeLogs"] = false,
                ["tags"] = new Dictionary<string, string> { ["turn_id"] = turnId }
            };
            string reason = ReadReason(vote, reasons);
            if (reason != null) parameters["reason"] = reason;
            var response = await request("feedback/upload", parameters);
            if (!response.TryGetProperty("threadId", out var confirmed) || confirmed.GetString() != threadId)
                throw new InvalidOperationException("Codex did not confirm feedback for this conversation.");
        }
    }

    public sealed partial class ConversationDocument
    {
        private readonly CodexFeedbackHandoff _feedbackHandoff = new();
        private readonly HashSet<string> _pendingFeedback = new(StringComparer.Ordinal);

        private void PublishFeedbackIfIdle()
        {
            bool busy = IsWorking || _goalCommandRunning || _conversationGoal?.Status == "active" || _leadNativeWait != null ||
                _session.CompactionContinuation?.State == "observed" ||
                _helpers.Values.Any(helper => String(helper, "status") == "submitted");
            var message = _feedbackHandoff.TakeIfIdle(busy);
            if (message == null) return;
            _dirty = true;
            Post("messageFeedback", new { id = message.Id, canSendFeedback = true });
        }

        private async Task RateMessageAsync(JsonElement request)
        {
            string id = String(request, "id");
            string vote = String(request, "vote");
            var message = _session.Provider == "codex" ? _session.Messages.Find(item =>
                item.Id == id && item.Role == "assistant" && item.FeedbackTurnId != null) : null;
            if (message == null) throw new InvalidOperationException("Choose a completed Codex reply to rate.");
            if (message.SubmittedFeedback != null || !_pendingFeedback.Add(message.FeedbackTurnId)) return;

            try
            {
                var client = _codex;
                using var reopened = client == null ? new CodexConversationClient() : null;
                if (reopened != null)
                {
                    // A saved reply can be rated without resuming the thread or starting a model turn.
                    await reopened.StartHistoryAsync(SettingsService.Default.GetCodexBinaryPath()).WaitAsync(TimeSpan.FromSeconds(15));
                    client = reopened;
                }
                request.TryGetProperty("reasons", out var reasons);
                await CodexFeedbackHandoff.UploadAsync(client.RequestAsync, _session.ThreadId, message.FeedbackTurnId, vote, reasons);
                message.SubmittedFeedback = vote;
                SaveSubmittedFeedback();
            }
            catch (Exception error)
            {
                string prefix = message.SubmittedFeedback == null ? "Could not send feedback to Codex: " :
                    "Codex accepted the feedback, but the receipt could not be saved locally: ";
                Post("error", new { message = prefix + error.Message });
            }
            finally
            {
                _pendingFeedback.Remove(message.FeedbackTurnId);
                Post("messageFeedback", new { id, canSendFeedback = true, submittedFeedback = message.SubmittedFeedback });
            }
        }

        private void SaveSubmittedFeedback()
        {
            bool borrowed = _ownership == null;
            EnsureOwnership();
            try
            {
                _store.Save(_session, indexHistory: !_working && _dirty);
                _dirty = false;
            }
            finally { if (borrowed) ReleaseOwnership(); }
        }
    }
}
