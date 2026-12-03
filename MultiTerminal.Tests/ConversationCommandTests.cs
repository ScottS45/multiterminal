using System;
using System.Text.Json;
using MultiTerminal.Conversation;
using Xunit;

namespace MultiTerminal.Tests;

public sealed class ConversationCommandTests
{
    [Theory]
    [InlineData("/status", "Status", null)]
    [InlineData("/goal", "ViewGoal", null)]
    [InlineData("/GOAL status", "ViewGoal", null)]
    [InlineData("/goal  Verify both tasks\nKeep the original evidence", "StartGoal", "Verify both tasks\nKeep the original evidence")]
    [InlineData("/goal edit", "EditGoal", null)]
    [InlineData("/goal edit  Preserve the board and close the task", "EditGoal", "Preserve the board and close the task")]
    [InlineData("/goal pause", "PauseGoal", null)]
    [InlineData("/goal resume", "ResumeGoal", null)]
    [InlineData("/goal clear", "ClearGoal", null)]
    public void ParsesGoalAndStatusCommands(string text, string kind, string objective)
    {
        var command = ConversationCommand.Parse(text);
        Assert.Equal(kind, command.Kind.ToString());
        Assert.Equal(objective, command.Objective);
    }

    [Fact]
    public void RequiresExactCommandBoundariesAndValidArguments()
    {
        Assert.Null(ConversationCommand.Parse("/goalpost"));
        Assert.Null(ConversationCommand.Parse("Help with /goal"));
        Assert.Null(ConversationCommand.Parse("/compact"));
        Assert.Throws<InvalidOperationException>(() => ConversationCommand.Parse("/goal clear extra"));
        Assert.Throws<InvalidOperationException>(() => ConversationCommand.Parse("/status extra"));
        Assert.Throws<InvalidOperationException>(() => ConversationCommand.Parse("/goal " + new string('a', 4001)));
    }

    [Fact]
    public void NativeDraftsNeverCarryTerminalControlCharacters()
    {
        Assert.Equal("/", ConversationCommand.ParseNativeDraft("/commands"));
        Assert.Equal("/plan Review the task", ConversationCommand.ParseNativeDraft("/plan Review the task"));
        Assert.Null(ConversationCommand.ParseNativeDraft("/plan Review\n/clear"));
        Assert.Null(ConversationCommand.ParseNativeDraft("/status \u001b[200~"));
        Assert.Null(ConversationCommand.ParseNativeDraft("/root/path"));
    }

    [Fact]
    public void ReadsOnlyTheExpectedNativeThreadGoal()
    {
        using var payload = JsonDocument.Parse("""
            {"goal":{"threadId":"thread","objective":"Verify", "status":"paused",
                "tokensUsed":70,"timeUsedSeconds":21,"tokenBudget":100}}
            """);
        var goal = ConversationGoal.Read(payload.RootElement, "thread");
        Assert.Equal(new ConversationGoal("Verify", "paused", 70, 100, 21), goal);
        Assert.Throws<InvalidOperationException>(() => ConversationGoal.Read(payload.RootElement, "other-thread"));
        Assert.Null(ConversationGoal.Read(JsonSerializer.SerializeToElement(new { goal = (object)null }), "thread"));
    }
}
