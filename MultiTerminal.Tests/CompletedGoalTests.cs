using System.Text.Json;
using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public sealed class CompletedGoalTests
{
    private static JsonElement Goal(string status, int createdAt = 1) => JsonSerializer.SerializeToElement(new
    {
        goal = new { threadId = "thread", objective = "Fixture", status, createdAt, tokensUsed = 4, timeUsedSeconds = 2 }
    });

    [Fact]
    public async Task CompletedGoalIsClearedOnTheNativeThreadAsAnAutomaticMutation()
    {
        var expected = ConversationGoal.Read(Goal("complete"), "thread");
        var methods = new List<string>();
        Task<JsonElement> Request(string method, object parameters)
        {
            methods.Add(method);
            if (method == "thread/goal/get") return Task.FromResult(Goal("complete"));
            var fields = JsonSerializer.SerializeToElement(parameters);
            Assert.Equal("thread", fields.GetProperty("threadId").GetString());
            Assert.Equal("automatic", fields.GetProperty("origin").GetString());
            return Task.FromResult(JsonSerializer.SerializeToElement(new { cleared = true }));
        }

        Assert.Null(await ConversationGoal.ClearCompletedAsync(Request, "thread", expected, () => true));
        Assert.Equal(new[] { "thread/goal/get", "thread/goal/clear" }, methods);
    }

    [Theory]
    [InlineData("paused", 1, true)]
    [InlineData("blocked", 1, true)]
    [InlineData("active", 1, true)]
    [InlineData("budgetLimited", 1, true)]
    [InlineData("usageLimited", 1, true)]
    [InlineData("complete", 2, true)]
    [InlineData("complete", 1, false)]
    public async Task ChangedOrUnfinishedGoalsArePreserved(string status, int createdAt, bool stillCurrent)
    {
        var expected = ConversationGoal.Read(Goal("complete"), "thread");
        Task<JsonElement> Request(string method, object parameters)
        {
            Assert.Equal("thread/goal/get", method);
            Assert.Equal("thread", JsonSerializer.SerializeToElement(parameters).GetProperty("threadId").GetString());
            return Task.FromResult(Goal(status, createdAt));
        }

        var current = await ConversationGoal.ClearCompletedAsync(Request, "thread", expected, () => stillCurrent);
        Assert.Equal(status, current.Status);
        Assert.Equal(createdAt, current.CreatedAt);
    }
}
