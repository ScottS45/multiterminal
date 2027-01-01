using System.Text.Json;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public sealed class CodexFeedbackTests
{
    [Fact]
    public void PublishesOnlyTheFinalReplyAfterControlReturns()
    {
        var feedback = new CodexFeedbackHandoff();
        var commentary = new ConversationMessage { Text = "Working" };
        var partial = new ConversationMessage { Text = "Partial" };
        var final = new ConversationMessage { Text = "Done" };
        feedback.Start("turn");
        feedback.Observe("turn", commentary, "commentary");
        feedback.Observe("turn", partial, "partial_answer");
        feedback.Observe("turn", final, "final_answer");
        feedback.Observe("turn", new ConversationMessage { Text = "Unclassified" }, null);
        Assert.Null(feedback.TakeIfIdle(false));
        feedback.Complete("other-turn", true);
        Assert.Null(feedback.TakeIfIdle(false));
        feedback.Complete("turn", true);
        Assert.Null(feedback.TakeIfIdle(true));
        Assert.Same(final, feedback.TakeIfIdle(false));
        Assert.Equal("turn", final.FeedbackTurnId);
        Assert.Null(commentary.FeedbackTurnId);
        Assert.Null(partial.FeedbackTurnId);
        Assert.Null(feedback.TakeIfIdle(false));
    }

    [Fact]
    public void HandlesOlderModelsAndSkipsInterruptedOrCommentaryOnlyTurns()
    {
        var feedback = new CodexFeedbackHandoff();
        var old = new ConversationMessage { Text = "Unclassified" };
        feedback.Start("cancelled");
        feedback.Observe("cancelled", old, null);
        feedback.Complete("cancelled", false);
        Assert.Null(feedback.TakeIfIdle(false));
        feedback.Start("commentary");
        feedback.Observe("commentary", new ConversationMessage { Text = "Unclassified preamble" }, null);
        feedback.Observe("commentary", old, "commentary");
        feedback.Complete("commentary", true);
        Assert.Null(feedback.TakeIfIdle(false));
        feedback.Start("legacy");
        feedback.Observe("legacy", old, null);
        feedback.Complete("legacy", true);
        Assert.Same(old, feedback.TakeIfIdle(false));
    }

    [Theory]
    [InlineData("up", "good_result")]
    [InlineData("down", "bad_result")]
    public async Task UsesNativeClassificationAndIdsWithoutAttachments(string vote, string classification)
    {
        await CodexFeedbackHandoff.UploadAsync((method, parameters) =>
        {
            Assert.Equal("feedback/upload", method);
            var payload = JsonSerializer.SerializeToElement(parameters);
            Assert.Equal(classification, payload.GetProperty("classification").GetString());
            Assert.Equal("thread", payload.GetProperty("threadId").GetString());
            Assert.False(payload.GetProperty("includeLogs").GetBoolean());
            Assert.Equal("turn", payload.GetProperty("tags").GetProperty("turn_id").GetString());
            Assert.Equal(4, payload.EnumerateObject().Count());
            return Task.FromResult(JsonSerializer.SerializeToElement(new { threadId = "thread" }));
        }, "thread", "turn", vote);
    }

    [Fact]
    public async Task RejectsAReceiptForAnotherThread()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() => CodexFeedbackHandoff.UploadAsync((_, _) =>
            Task.FromResult(JsonSerializer.SerializeToElement(new { threadId = "different" })), "thread", "turn", "up"));
    }

    [Theory]
    [InlineData("up")]
    [InlineData("down")]
    public async Task SendsSelectedReasonsInTheNativeReasonField(string vote)
    {
        var choices = CodexFeedbackHandoff.Reasons[vote];
        var selected = JsonSerializer.SerializeToElement(new[] { choices[3], choices[0] });
        await CodexFeedbackHandoff.UploadAsync((_, parameters) =>
        {
            var payload = JsonSerializer.SerializeToElement(parameters);
            Assert.Equal($"{choices[0]}; {choices[3]}", payload.GetProperty("reason").GetString());
            Assert.False(payload.GetProperty("includeLogs").GetBoolean());
            Assert.Equal(5, payload.EnumerateObject().Count());
            return Task.FromResult(JsonSerializer.SerializeToElement(new { threadId = "thread" }));
        }, "thread", "turn", vote, selected);
    }

    [Theory]
    [InlineData("[\"Incorrect result\"]")]
    [InlineData("[\"Verified the result\",\"Verified the result\"]")]
    [InlineData("[\"Arbitrary text\"]")]
    [InlineData("[123]")]
    public async Task RejectsInvalidReasonsBeforeSending(string reasons)
    {
        using var selected = JsonDocument.Parse(reasons);
        await Assert.ThrowsAsync<ArgumentException>(() => CodexFeedbackHandoff.UploadAsync((_, _) =>
            throw new InvalidOperationException("Feedback should not be sent."), "thread", "turn", "up", selected.RootElement));
    }
}
