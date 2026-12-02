using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        private const string UserQuestionRequest = "item/tool/requestUserInput";
        private readonly HashSet<string> _questionResponsesSent = new(StringComparer.Ordinal);

        internal static Dictionary<string, object> ValidateQuestionAnswers(JsonElement parameters, JsonElement answers)
        {
            if (answers.ValueKind != JsonValueKind.Object ||
                !parameters.TryGetProperty("questions", out var questions) || questions.ValueKind != JsonValueKind.Array ||
                questions.GetArrayLength() == 0)
                throw new InvalidOperationException("This question does not have a valid answer form.");

            var response = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var question in questions.EnumerateArray())
            {
                string id = String(question, "id");
                string label = String(question, "header", "the question");
                if (string.IsNullOrWhiteSpace(id) || !answers.TryGetProperty(id, out var submitted) ||
                    submitted.ValueKind != JsonValueKind.Object || !submitted.TryGetProperty("answers", out var values) ||
                    values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != 1 ||
                    values[0].ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(values[0].GetString()))
                    throw new InvalidOperationException($"Enter an answer for {label}.");

                string answer = values[0].GetString();
                bool allowsCustomAnswer = question.TryGetProperty("isOther", out var other) && other.ValueKind == JsonValueKind.True;
                if (!allowsCustomAnswer && question.TryGetProperty("options", out var options) &&
                    options.ValueKind == JsonValueKind.Array && options.GetArrayLength() > 0 &&
                    !options.EnumerateArray().Any(option => String(option, "label") == answer))
                    throw new InvalidOperationException($"Choose a listed answer for {label}.");
                response.Add(id, new { answers = new[] { answer } });
            }
            if (answers.EnumerateObject().Count() != response.Count)
                throw new InvalidOperationException("Send one answer for each question in this request.");
            return response;
        }

        private async Task AnswerQuestionAsync(JsonElement request)
        {
            string cardId = String(request, "id", "");
            if (string.IsNullOrEmpty(cardId)) return;
            if (!_approvals.TryGetValue(cardId, out var approval))
            {
                Post("approvalResolved", new { id = cardId });
                return;
            }
            if (approval.Method != UserQuestionRequest) return;
            if (!_questionResponsesSent.Add(cardId)) return;

            try
            {
                var answers = ValidateQuestionAnswers(approval.Parameters,
                    request.TryGetProperty("answers", out var values) ? values : default);
                var client = _codex ?? throw new InvalidOperationException("Codex is disconnected.");
                // Keep the request pending until the native server reports that it resolved the request.
                await client.RespondAsync(approval.Id, new { answers });
            }
            catch (Exception error)
            {
                _questionResponsesSent.Remove(cardId);
                if (_approvals.ContainsKey(cardId)) Post("questionAnswerFailed", new { id = cardId, message = error.Message });
            }
        }
    }
}
