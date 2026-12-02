using MultiTerminal.Conversation;

namespace MultiTerminal.Tests;

public class HelperIdleTrackerTests
{
    [Theory]
    [InlineData("completed", "completed", false, null, false, true)]
    [InlineData("idle", "completed", true, "done", false, true)]
    [InlineData("completed", "completed", true, "in_progress", false, false)]
    [InlineData("completed", "completed", true, null, false, false)]
    [InlineData("idle", "completed", false, null, true, false)]
    [InlineData("idle", null, false, null, false, false)]
    [InlineData("running", "completed", true, "done", false, false)]
    [InlineData("disconnected", "completed", false, null, false, false)]
    [InlineData("failed", "failed", false, null, false, false)]
    public void AutomaticViewCleanupLeavesUnfinishedOrUnverifiedWorkVisible(string status, string turnStatus,
        bool hasAssignment, string taskStatus, bool pendingAttention, bool expected)
    {
        Assert.Equal(expected, ConversationDocument.HelperCanCloseViewAutomatically(status, turnStatus, hasAssignment,
            taskStatus, pendingAttention));
    }

    [Fact]
    public void ReportsOncePerObservedIdleEpisodeAndExcludesIneligibleTasks()
    {
        var tracker = new HelperIdleTracker();
        var now = new DateTime(2026, 11, 28, 0, 0, 0, DateTimeKind.Utc);
        var threshold = TimeSpan.FromMinutes(30);
        tracker.ObserveIdle("a", now);
        tracker.ObserveIdle("a", now.AddMinutes(5));
        tracker.ObserveIdle("blocked", now);
        bool Eligible(string id) => id != "blocked";
        Assert.Equal(TimeSpan.FromMinutes(1), tracker.NextDelay(now.AddMinutes(29), threshold, Eligible));
        Assert.Equal(new[] { "a" }, tracker.TakeDue(now.AddMinutes(30), threshold, Eligible));
        Assert.Empty(tracker.TakeDue(now.AddMinutes(90), threshold, Eligible));
        Assert.Null(tracker.NextDelay(now.AddMinutes(90), threshold, Eligible));
        Assert.True(tracker.ObserveActivity("a"));
        tracker.ObserveIdle("a", now.AddHours(2));
        Assert.Equal(new[] { "a" }, tracker.TakeDue(now.AddHours(2).AddMinutes(30), threshold, Eligible));
    }
}
