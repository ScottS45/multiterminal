using MultiTerminal.Conversation;
using System.Reflection;
using System.Text.Json;

namespace MultiTerminal.Tests;

public class HelperTaskBindingTests
{
    [Theory]
    [InlineData("handoff required", "idle", "completed", true)]
    [InlineData("disconnected", "running", "completed", false)]
    [InlineData("handoff required", "idle", "interrupted", false)]
    [InlineData("failed", "idle", "completed", false)]
    [InlineData("disconnected", "completed", "interrupted", false)]
    [InlineData("disconnected", "completed", null, true)]
    public void RecognizesCompletedResponsesWithoutTreatingAStalePriorTurnAsCurrent(string status, string previous, string turn, bool finished)
    {
        Assert.Equal(finished, ConversationDocument.HelperHasFinishedResponse(status, previous, turn));
    }

    [Fact]
    public async Task NativeDispatchLinksOnceAndCompletionLeavesBoardWorkOutstanding()
    {
        string state = Path.Combine(Path.GetTempPath(), "mt-handoff-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(state);
        string originalState = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
        string originalWorktrees = Environment.GetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE");
        var outcome = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
                Environment.SetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE", "off");
                using (var broker = new MultiTerminal.MCPServer.Services.MessageBroker())
                using (var view = new ConversationDocument(broker, new MultiTerminal.Models.Project
                    { Id = "fixture-project", Name = "Fixture", Path = state }, MultiTerminal.Models.TerminalKind.Codex))
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
                    var session = (ConversationSession)typeof(ConversationDocument).GetField("_session", flags).GetValue(view);
                    session.ThreadId = Guid.NewGuid().ToString("D");
                    session.AutoCheckpoint = false;
                    typeof(ConversationDocument).GetField("_ownership", flags).SetValue(view, new ConversationStore().AcquireOwnership(session));
                    var identity = (Dictionary<string, string>)typeof(ConversationDocument).GetMethod("RegisterIdentity", flags).Invoke(view, null);
                    var foreground = broker.CreateTask("Foreground", "Lead work", "User", "todo", "normal", session.ProjectId);
                    Assert.True(broker.ClaimTask(foreground.TaskId, identity["MULTITERMINAL_NAME"], expectedProjectId: session.ProjectId).Success);
                    var created = broker.CreateTask("Implement fixture", "One writer", "User", "todo", "normal", session.ProjectId);
                    Assert.True(created.Success);
                    Assert.True(broker.ClaimTask(created.TaskId, identity["MULTITERMINAL_NAME"], expectedProjectId: session.ProjectId).Success);
                    var task = broker.GetTask(created.TaskId);
                    Assert.Equal("queued", task.SubStatus);
                    var notify = typeof(ConversationDocument).GetMethod("HandleNotification", flags);
                    string helper = Guid.NewGuid().ToString("D");
                    void Notify(string method, object data) => notify.Invoke(view, new object[] { method, JsonSerializer.SerializeToElement(data) });
                    var dispatch = new { threadId = session.ThreadId, item = new { id = "dispatch", type = "collabAgentToolCall", tool = "spawnAgent",
                        senderThreadId = session.ThreadId, receiverThreadIds = new[] { helper }, status = "completed",
                        prompt = $"MultiTerminal assignment: {task.Id} {task.UpdatedAt:O}\nImplement the bounded fixture." } };
                    Notify("item/completed", dispatch);
                    Assert.Empty(session.HelperTaskBindings);
                    var verified = (HashSet<string>)typeof(ConversationDocument).GetField("_verifiedHelperIds", flags).GetValue(view);
                    verified.Add(helper);
                    Notify("item/completed", dispatch);
                    Notify("item/completed", dispatch);
                    Assert.Equal(task.Id, session.HelperTaskIds[helper]);
                    Assert.Single(session.HelperTaskBindings);
                    var second = broker.CreateTask("Independent fixture", "Separate writer", "User", "todo", "normal", session.ProjectId);
                    Assert.True(broker.ClaimTask(second.TaskId, identity["MULTITERMINAL_NAME"], expectedProjectId: session.ProjectId).Success);
                    var secondTask = broker.GetTask(second.TaskId);
                    string secondHelper = Guid.NewGuid().ToString("D");
                    verified.Add(secondHelper);
                    Notify("item/completed", new { threadId = session.ThreadId, item = new { id = "second-dispatch",
                        type = "collabAgentToolCall", tool = "spawnAgent", senderThreadId = session.ThreadId,
                        receiverThreadIds = new[] { secondHelper }, status = "completed",
                        prompt = $"MultiTerminal assignment: {secondTask.Id} {secondTask.UpdatedAt:O}\nImplement the independent fixture." } });
                    Assert.Equal(secondTask.Id, session.HelperTaskIds[secondHelper]);
                    Notify("turn/started", new { threadId = secondHelper });
                    Notify("turn/completed", new { threadId = helper, turn = new { status = "completed" } });
                    Assert.Throws<InvalidOperationException>(() => view.CloseHelperView(secondHelper));
                    Assert.Equal("queued", broker.GetTask(secondTask.Id).SubStatus);
                    Notify("turn/completed", new { threadId = secondHelper, turn = new { status = "completed" } });
                    view.CloseHelperView(secondHelper);
                    Assert.Equal("queued", broker.GetTask(task.Id).SubStatus);
                    Assert.Equal("active", broker.GetTask(foreground.TaskId).SubStatus);
                    view.CloseHelperView(helper);
                    Assert.True(session.Helpers[helper].GetProperty("viewClosed").GetBoolean());
                    Assert.Equal(task.Id, session.HelperTaskIds[helper]);
                    Assert.Equal("in_progress", broker.GetTask(task.Id).Status);
                    Notify("turn/started", new { threadId = helper });
                    Assert.False(session.Helpers[helper].GetProperty("viewClosed").GetBoolean());
                    Assert.Throws<InvalidOperationException>(() => view.CloseHelperView(helper));
                    var saved = new ConversationStore().Load(session.Id, session.ProjectId);
                    Assert.Contains(saved.HelperTaskBindings, entry => entry.TaskId == task.Id);
                    Assert.Contains(saved.HelperTaskBindings, entry => entry.TaskId == secondTask.Id);
                }
                outcome.SetResult();
            }
            catch (Exception error) { outcome.SetException(error); }
            finally
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", originalState);
                Environment.SetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE", originalWorktrees);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await outcome.Task.WaitAsync(TimeSpan.FromSeconds(20));
        thread.Join();
    }

    [Fact]
    public void DispatchHeaderRequiresCurrentActiveOwnerAndProject()
    {
        const string header = "MultiTerminal assignment: task 2026-11-29T03:00:00.123456Z";
        Assert.True(ConversationDocument.TryReadNativeAssignment(header + "\r\nScoped implementation", out var taskId, out var revision));
        Assert.False(ConversationDocument.TryReadNativeAssignment("Quoted evidence\n" + header, out _, out _));
        var task = new MultiTerminal.MCPServer.Models.KanbanTask { Id = taskId, ProjectId = "project",
            Assignee = "lead", Status = "in_progress", SubStatus = "active", UpdatedAt = revision };
        var binding = new HelperTaskBinding { TaskId = taskId, ProjectId = task.ProjectId,
            RootThreadId = Guid.NewGuid().ToString("D"), NativeThreadId = Guid.NewGuid().ToString("D"),
            ExpectedAssignee = task.Assignee, ExpectedUpdatedAt = revision };
        Assert.True(ConversationDocument.CurrentNativeAssignment(binding, task));
        task.UpdatedAt = revision.AddTicks(1);
        Assert.False(ConversationDocument.CurrentNativeAssignment(binding, task));
        task.UpdatedAt = revision;
        task.SubStatus = "queued";
        Assert.True(ConversationDocument.CurrentNativeAssignment(binding, task));
        task.SubStatus = "paused";
        Assert.False(ConversationDocument.CurrentNativeAssignment(binding, task));
        task.SubStatus = "active";
        task.Assignee = "other";
        Assert.False(ConversationDocument.CurrentNativeAssignment(binding, task));
        task.Assignee = "lead";
        task.ProjectId = "other";
        Assert.False(ConversationDocument.CurrentNativeAssignment(binding, task));
    }

    [Fact]
    public void FreshAssignmentCarriesRecordedWorkAndVerificationWithoutHistory()
    {
        var task = new MultiTerminal.MCPServer.Models.KanbanTask { Id = "same-task", Title = "Implement fix",
            Description = "Keep scope bounded", ContinuationNotes = "Outstanding: test parser. Evidence: parser.cs",
            ImplementationSummary = "Found the cause", TestResults = "Baseline test passed" };
        string prompt = ConversationDocument.TaskRunPrompt(task);
        Assert.Contains(task.Id, prompt);
        Assert.Contains(task.ContinuationNotes, prompt);
        Assert.Contains(task.ImplementationSummary, prompt);
        Assert.Contains(task.TestResults, prompt);
    }

    [Fact]
    public void NativeMessageCompletionDoesNotClaimRecipientAcknowledgement()
    {
        Assert.Equal("submitted", ConversationDocument.NativeMessageStatus("inProgress"));
        Assert.Equal("submitted; acknowledgement unknown", ConversationDocument.NativeMessageStatus("completed"));
        Assert.Equal("failed", ConversationDocument.NativeMessageStatus("failed"));
        Assert.Equal("delivery unknown", ConversationDocument.NativeMessageStatus("interrupted"));
    }

    [Fact]
    public void PartialNativeEventPreservesAssignmentAndRecoveryDetails()
    {
        var previous = JsonSerializer.SerializeToElement(new { id = "helper", assignment = "Complete the assigned work",
            recoveryError = "Original thread unavailable", model = "saved-model", status = "idle" });
        var merged = ConversationDocument.MergeHelperMetadata(previous, new { id = "helper", model = (string)null, status = "running" });
        Assert.Equal("Complete the assigned work", merged.GetProperty("assignment").GetString());
        Assert.Equal("Original thread unavailable", merged.GetProperty("recoveryError").GetString());
        Assert.Equal("saved-model", merged.GetProperty("model").GetString());
        Assert.Equal("running", merged.GetProperty("status").GetString());
    }

    [Fact]
    public void BoardAssignmentOverridesLegacyTurnCompletionForRecovery()
    {
        Assert.False(ConversationDocument.HelperIsHistorical("in_progress", true, true));
        Assert.True(ConversationDocument.HelperIsHistorical("done", true, false));
        Assert.False(ConversationDocument.HelperIsHistorical("todo", true, true));
        Assert.True(ConversationDocument.HelperIsHistorical(null, false, true));
        Assert.False(ConversationDocument.HelperIsHistorical(null, false, false));
        Assert.True(ConversationDocument.HelperWasClosed("handoff required", "shutdown"));
        Assert.True(ConversationDocument.HelperWasClosed("disconnected", "shutdown"));
        Assert.False(ConversationDocument.HelperWasClosed("running", "shutdown"));
    }

    [Fact]
    public void SavedBindingRequiresSameRootScopeOwnerAndRevision()
    {
        string root = Path.Combine(Path.GetTempPath(), "mt-binding-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConversationStore(root);
            var revision = DateTime.UtcNow;
            string rootId = Guid.NewGuid().ToString("D"), helperId = Guid.NewGuid().ToString("D");
            var session = new ConversationSession { ProjectId = "project", ThreadId = rootId };
            session.HelperTaskBindings.Add(new HelperTaskBinding { NativeThreadId = helperId, RootThreadId = rootId, ProjectId = "project", TaskId = "task", ExpectedAssignee = "owner", ExpectedUpdatedAt = revision });
            session.HelperTaskBindings.Add(new HelperTaskBinding { NativeThreadId = helperId, RootThreadId = rootId, ProjectId = "project", TaskId = "old-task", ExpectedAssignee = "old-owner", ExpectedUpdatedAt = revision.AddDays(-1) });
            store.Save(session, false);
            var history = store.Load(session.Id, "project").HelperTaskBindings;
            Assert.Equal(2, history.Count);
            Assert.Equal("old-task", history[1].TaskId);
            var binding = history[0];
            Assert.True(ConversationDocument.BindingMatches(binding, rootId, "project", helperId, "task", "owner", revision));
            Assert.False(ConversationDocument.BindingMatches(binding, Guid.NewGuid().ToString("D"), "project", helperId, "task", "owner", revision));
            Assert.False(ConversationDocument.BindingMatches(binding, rootId, "other", helperId, "task", "owner", revision));
            Assert.False(ConversationDocument.BindingMatches(binding, rootId, "project", helperId, "task", "other", revision));
            Assert.False(ConversationDocument.BindingMatches(binding, rootId, "project", helperId, "task", "owner", revision.AddTicks(1)));
            Assert.False(ConversationDocument.BindingMatches(binding, "invalid", "project", helperId, "task", "owner", revision));
            Assert.False(ConversationDocument.BindingMatches(binding, rootId, "project", "invalid", "task", "owner", revision));
            Assert.False(ConversationDocument.BindingMatches(binding, rootId, "project", helperId, "task", "owner", null));
            Assert.False(ConversationDocument.BindingMatches(null, rootId, "project", helperId, "task", "owner", revision));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
