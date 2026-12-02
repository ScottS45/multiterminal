using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Tests;

public class CompactionEligibilityTests
{
    [Fact]
    public void ContextCommandsPreserveAnOptionalNextAction()
    {
        Assert.True(CompactionEligibility.TryParseContextCommand("/clear verify the tests", out var next));
        Assert.Equal("verify the tests", next);
        Assert.True(CompactionEligibility.TryParseContextCommand("/compact", out next));
        Assert.Equal("", next);
        Assert.False(CompactionEligibility.TryParseContextCommand("/clearly", out _));
    }

    [Fact]
    public void NativeActivityAndInterruptionSuppressAutomaticContinuation()
    {
        var continued = new CompactionContinuationState { TurnId = "turn", ItemId = "compact", State = "observed" };
        CompactionEligibility.ObserveFollowingItem(continued, "turn", "compact");
        Assert.Equal("observed", continued.State);
        CompactionEligibility.ObserveFollowingItem(continued, "turn", "next");
        CompactionEligibility.FinishTurn(continued, "turn", "completed", false);
        Assert.Equal("native-continued", continued.State);
        var stopped = new CompactionContinuationState { TurnId = "turn", ItemId = "compact", State = "observed" };
        CompactionEligibility.FinishTurn(stopped, "turn", "completed", true);
        Assert.Equal("interrupted", stopped.State);
        var ended = new CompactionContinuationState { TurnId = "turn", ItemId = "compact", State = "observed" };
        CompactionEligibility.FinishTurn(ended, "turn", "completed", false);
        Assert.Equal("waiting-for-idle", ended.State);
        CompactionEligibility.FinishTurn(ended, "turn", "completed", false);
        Assert.Equal("waiting-for-idle", ended.State);
    }

    [Fact]
    public void RequiresExplicitOutstandingWorkInSameOwnedActiveRevision()
    {
        var revision = DateTime.UtcNow;
        var task = new KanbanTask { ProjectId = "project", Assignee = "owner", Status = "in_progress",
            SubStatus = "active", UpdatedAt = revision, ChecklistJson = "[{\"item\":\"verify\",\"status\":\"testing\"}]" };
        Assert.True(CompactionEligibility.HasPendingWork(task, "project", "owner", revision));
        Assert.False(CompactionEligibility.HasPendingWork(task, "other", "owner", revision));
        Assert.False(CompactionEligibility.HasPendingWork(task, "project", "other", revision));
        Assert.False(CompactionEligibility.HasPendingWork(task, "project", "owner", revision.AddTicks(1)));
        task.SubStatus = "paused";
        Assert.False(CompactionEligibility.HasPendingWork(task, "project", "owner", revision));
        task.SubStatus = "active";
        task.ChecklistJson = "[]";
        Assert.False(CompactionEligibility.HasPendingWork(task, "project", "owner", revision));
        Assert.True(CompactionEligibility.HasPendingWork(task, "project", "owner", revision, explicitNextAction: true));
        Assert.False(CompactionEligibility.HasPendingWork(task, "other", "owner", revision, explicitNextAction: true));
        task.ImplementationChecklistJson = "[{\"item\":\"verify\",\"done\":false}]";
        Assert.True(CompactionEligibility.HasPendingWork(task, "project", "owner", revision));
        task.ImplementationChecklistJson = "[]";
        task.ChecklistJson = "[null]";
        Assert.False(CompactionEligibility.HasPendingWork(task, "project", "owner", revision));
    }
}
