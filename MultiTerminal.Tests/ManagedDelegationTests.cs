using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Tests;

public class ManagedDelegationTests
{
    [Theory]
    [InlineData("completed", true, true)]
    [InlineData("review-needed", true, true)]
    [InlineData("stopped", true, true)]
    [InlineData("needs-attention", true, true)]
    [InlineData("running", true, false)]
    [InlineData("queued", false, false)]
    [InlineData("review-needed", false, false)]
    public void WakeNoticeRequiresAPersistedTerminalOutcome(string state, bool finished, bool expected)
    {
        var session = new ConversationSession
        {
            Id = "helper",
            Delegation = new ManagedDelegation
            {
                ParentConversationId = "lead", State = state,
                FinishedUtc = finished ? DateTime.UtcNow : null, Result = "untrusted helper output",
            },
        };
        var notice = ManagedDelegationNotice.FromSaved(session);
        Assert.Equal(expected, notice != null);
        if (notice == null) return;
        Assert.Equal("lead", notice.ParentConversationId);
        Assert.Equal("helper", notice.ConversationId);
        Assert.Contains(state, notice.LeadInstruction);
        Assert.Contains("get_delegation", notice.LeadInstruction);
        Assert.DoesNotContain(session.Delegation.Result, notice.LeadInstruction);
    }

    [Theory]
    [InlineData("review-needed", true, true)]
    [InlineData("completed", true, true)]
    [InlineData("stopped", false, true)]
    [InlineData("needs-attention", true, true)]
    [InlineData("running", true, false)]
    [InlineData("queued", false, true)]
    public void AcknowledgementPreservesTheSavedOutcome(string outcome, bool open, bool allowed)
    {
        var session = new ConversationSession
        {
            Id = "helper",
            Delegation = new ManagedDelegation { State = outcome, Result = "saved result" },
        };
        Assert.Equal(allowed, ManagedDelegationPolicy.CanAcknowledge(session, open));
        if (!allowed) return;
        var before = ManagedDelegationPolicy.Describe(session, open);
        session.Delegation.HandledUtc = DateTime.UtcNow;
        var after = ManagedDelegationPolicy.Describe(session, open);
        Assert.Equal(before with { HandledUtc = session.Delegation.HandledUtc }, after);
    }

    [Theory]
    [InlineData(null, "sonnet", "codex", true, null)]
    [InlineData("codex", "gpt-6.2-sol", "codex", true, "gpt-6.2-sol")]
    [InlineData("claude-code", "sonnet", "codex", true, null)]
    [InlineData("antigravity", "sonnet", "codex", true, null)]
    [InlineData("codex", "gpt-6.2-sol", "antigravity", true, null)]
    [InlineData("antigravity", "gemini-model", "antigravity", true, "gemini-model")]
    [InlineData("antigravity", "gemini-model", "codex", true, null)]
    [InlineData("antigravity", "sonnet", "claude-code", true, null)]
    [InlineData("codex", "gpt-6.2-sol", "chatgpt", false, null)]
    [InlineData(null, "gpt-6.2-sol", "claude-code", true, null)]
    [InlineData(null, "sonnet", "local", false, null)]
    public void ConversationRuntimeAllowsCodingClientsAndUsesCompatibleProfileDefaults(
        string runtime, string preferredModel, string provider, bool allowed, string modelDefault)
    {
        var profile = new TeamMemberProfile { RuntimeProvider = runtime, PreferredModel = preferredModel };
        Assert.Equal(allowed, MultiTerminal.Services.AiModelService.AllowsConversationRuntime(profile, provider));
        Assert.Equal(modelDefault, MultiTerminal.Services.AiModelService.PreferredConversationModel(profile, provider));
    }

    [Theory]
    [InlineData("codex", "antigravity", true)]
    [InlineData("antigravity", "codex", true)]
    [InlineData("codex", "local", true)]
    [InlineData("antigravity", "local", true)]
    [InlineData("local", "codex", false)]
    [InlineData("codex", "claude-code", false)]
    [InlineData("claude-code", "antigravity", false)]
    [InlineData("antigravity", "antigravity", false)]
    public void RoutesOnlyBetweenAllowedProviders(string lead, string target, bool allowed)
    {
        Assert.Equal(allowed, ManagedDelegationPolicy.IsCrossProvider(lead, target));
    }

    [Theory]
    [InlineData("gpt-6-luna", true)]
    [InlineData("gpt-6.1-terra", true)]
    [InlineData("gpt-6.2-sol", false)]
    [InlineData(null, false)]
    public void SameProviderManagedDispatchRequiresAnExplicitQualifiedModel(string model, bool allowed)
    {
        var profile = new TeamMemberProfile { RuntimeProvider = "codex", PreferredModel = model };
        Assert.Equal(allowed, ManagedDelegationPolicy.AllowsManagedRoute("codex", "codex", profile));
        Assert.False(ManagedDelegationPolicy.AllowsManagedRoute("antigravity", "antigravity", profile));
    }
    [Theory]
    [InlineData("Review: draft", "/review")]
    [InlineData("VERIFY limits", "/validate")]
    [InlineData("Compare two approaches", "/architect")]
    [InlineData("Summarize notes", "/fast")]
    [InlineData("Deploy build", null)]
    [InlineData("ReviewAndEdit", null)]
    public void AutomaticLocalRoutingRequiresAnAdvisoryTitle(string title, string mode)
    {
        Assert.Equal(mode, ManagedDelegationPolicy.AdvisoryMode(title));
    }

    [Fact]
    public void LocalAdvisoryLinksResultWithoutOwningTheTask()
    {
        var profile = ManagedDelegationPolicy.LocalReviewer();
        Assert.Equal("local", MultiTerminal.Services.AiModelService.GetRuntimeProvider(profile));
        var session = new ConversationSession { ProjectId = "p", Provider = "local", ProfileId = profile.Id,
            LinkedTaskId = "card", Delegation = new ManagedDelegation { ParentConversationId = "lead", State = "review-needed" } };
        Assert.Same(session, ManagedDelegationPolicy.FindRetry([session], "lead", "card"));
        Assert.Null(ManagedDelegationPolicy.FindRetry([session], "other", "card"));
        var result = ManagedDelegationPolicy.Describe(session, false, new KanbanTask { Id = "card", ProjectId = "p", Status = "todo" });
        Assert.Equal("card", result.TaskId);
        Assert.False(result.BoardCompleted);
        Assert.Null(session.TaskId);
    }

    [Fact]
    public void AutomaticReasoningKeepsTheAdvisoryTitleFilter()
    {
        Assert.True(ManagedDelegationPolicy.AutomaticLocal("auto-qwen27"));
        Assert.False(ManagedDelegationPolicy.AutomaticLocal("local-qwen27"));
        Assert.Equal("auto-local", ManagedDelegationPolicy.LocalProfile("auto-qwen27").Id);
        Assert.Equal("auto-local", ManagedDelegationPolicy.LocalProfile("auto-local").Id);
        Assert.True(ManagedDelegationPolicy.MatchesPreviousProfile("auto-qwen27", "local-qwen27"));
        Assert.True(ManagedDelegationPolicy.MatchesPreviousProfile("auto-local", "local-qwen4"));
        Assert.False(ManagedDelegationPolicy.MatchesPreviousProfile("local-qwen27", "auto-local"));
        Assert.Null(ManagedDelegationPolicy.AdvisoryMode("Edit OrderDesk"));
        Assert.Equal("/review", ManagedDelegationPolicy.AdvisoryMode("Review OrderDesk"));
        Assert.Equal("/fast", ManagedDelegationPolicy.AdvisoryMode("Analyze reviewed measurements"));
        Assert.Equal("/extract", ManagedDelegationPolicy.AdvisoryMode("Classify reviewed findings"));
        Assert.Equal("/propose", ManagedDelegationPolicy.AdvisoryMode("Draft a SQL implementation"));
        Assert.Null(ManagedDelegationPolicy.AdvisoryMode("Implement a write to production"));
    }

    [Theory]
    [InlineData("auto-local", null)]
    [InlineData("auto-qwen27", null)]
    [InlineData("local-qwen27", "reasoning")]
    [InlineData("local-qwen4", "q4")]
    [InlineData("q4-tandem-think", "q4-tandem-think")]
    [InlineData("q38-tandem-iq3", "q38-tandem-iq3")]
    [InlineData(null, "q4")]
    public void LocalBridgeOmitsOnlyAutomaticInferenceProfile(string profileId, string expected)
    {
        var session = new ConversationSession { ProfileId = profileId, WorkingDirectory = "project-folder",
            Delegation = new ManagedDelegation { WorkloadClass = "mechanical" } };
        var request = ConversationDocument.BuildLocalRequest(session, "linked card", "/review Evidence.", []);
        Assert.Equal("project", request["work_kind"]);
        Assert.Equal("project-folder", request["folder"]);
        if (expected == null)
        {
            Assert.False(request.ContainsKey("profile"));
            Assert.Equal("mechanical", request["workload_class"]);
        }
        else
        {
            Assert.Equal(expected, request["profile"]);
            Assert.False(request.ContainsKey("workload_class"));
        }
    }

    [Fact]
    public void ReasoningProfileUsesLocalAdvisoryRuntime()
    {
        var profile = ManagedDelegationPolicy.LocalProfile(ManagedDelegationPolicy.LocalReasoningId);
        Assert.Equal("reasoning", profile.PreferredModel);
        Assert.Equal("local", MultiTerminal.Services.AiModelService.GetRuntimeProvider(profile));
        Assert.True(ManagedDelegationPolicy.IsLocalProfile(profile.Id));
        Assert.False(ManagedDelegationPolicy.IsLocalProfile("other"));
    }

    [Theory]
    [InlineData("local", true, true, "lead")]
    [InlineData("local", true, false, "lead")]
    [InlineData("local", false, false, null)]
    [InlineData("antigravity", true, true, "lead")]
    [InlineData("codex", true, true, "lead")]
    [InlineData("codex", true, false, null)]
    public void ResolvesHelperWorkspaceForNewAndSavedDelegations(
        string provider, bool delegated, bool agentWorkspace, string expectedParent)
    {
        var session = new ConversationSession
        {
            Provider = provider,
            Delegation = delegated ? new ManagedDelegation { ParentConversationId = "lead", AgentWorkspace = agentWorkspace } : null
        };
        Assert.Equal(expectedParent, ManagedDelegationPolicy.WorkspaceParent(session));
    }

    [Fact]
    public void DispatchKeepsProjectAssignmentPauseAndLeadBoundaries()
    {
        var card = new KanbanTask { Id = "child", ProjectId = "p", Status = "todo", Assignee = "Apollo" };
        Assert.Null(ManagedDelegationPolicy.ValidateTask(card, "p", "lead", "Apollo"));
        Assert.NotNull(ManagedDelegationPolicy.ValidateTask(card, "other", "lead", "Apollo"));
        Assert.NotNull(ManagedDelegationPolicy.ValidateTask(card, "p", "child", "Apollo"));
        Assert.NotNull(ManagedDelegationPolicy.ValidateTask(card, "p", "lead", "Sophia"));
        card.PausedAt = DateTime.UtcNow;
        Assert.NotNull(ManagedDelegationPolicy.ValidateTask(card, "p", "lead", "Apollo"));
        card.PausedAt = null;
        card.Status = "in_progress";
        Assert.NotNull(ManagedDelegationPolicy.ValidateTask(card, "p", "lead", "Apollo"));
    }

    [Theory]
    [InlineData("p", "task", "done", "completed", true)]
    [InlineData("p", "task", "todo", "review-needed", false)]
    [InlineData("other", "task", "done", "review-needed", false)]
    [InlineData("p", "other", "done", "review-needed", false)]
    public void ReadsLateAcceptanceOnlyFromTheLinkedCard(string project, string task, string boardStatus, string state, bool completed)
    {
        var session = new ConversationSession
        {
            ProjectId = "p", TaskId = "task", Delegation = new ManagedDelegation { State = "review-needed", Result = "saved result" }
        };
        var result = ManagedDelegationPolicy.Describe(session, open: false,
            new KanbanTask { Id = task, ProjectId = project, Status = boardStatus });
        Assert.Equal(state, result.State);
        Assert.Equal(completed, result.BoardCompleted);
        Assert.Equal(project == "p" && task == "task" ? boardStatus : null, result.TaskStatus);
        Assert.Equal("saved result", result.Result);
        Assert.Equal("review-needed", session.Delegation.State);
    }

    [Fact]
    public void SavedDispatchCanBeReadAfterRestartWithoutReplayingAProviderTurn()
    {
        string directory = Path.Combine(Path.GetTempPath(), "multiterminal-delegation-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConversationStore(directory);
            var parent = Guid.NewGuid().ToString("N");
            var child = new ConversationSession
            {
                ProjectId = "p", TaskId = "task", Provider = "antigravity", ProfileId = "Sophia",
                Delegation = new ManagedDelegation { ParentConversationId = parent, State = "running" }
            };
            store.Save(child, false);
            var reopened = new ConversationStore(directory);
            Assert.Null(ManagedDelegationPolicy.FindRetry(reopened.ListMetadata("other"), parent, "task"));
            var pending = ManagedDelegationPolicy.FindRetry(reopened.ListMetadata("p"), parent, "task");
            Assert.Equal(child.Id, pending.Id);
            Assert.Equal("interrupted", ManagedDelegationPolicy.Describe(pending, open: false).State);

            var interrupted = reopened.Load(child.Id, "p");
            Assert.Throws<InvalidOperationException>(() => ConversationDocument.SaveManagedAcknowledgement(reopened, interrupted, open: true));
            ConversationDocument.SaveManagedAcknowledgement(reopened, interrupted, open: false);
            var restored = new ConversationStore(directory).LoadMetadata(child.Id, "p");
            Assert.Equal("interrupted", ManagedDelegationPolicy.Describe(restored, open: true).State);
            Assert.NotNull(restored.Delegation.HandledUtc);
            Assert.NotNull(restored.Delegation.FinishedUtc);
            Assert.Equal(child.Id, ManagedDelegationPolicy.FindRetry([restored], parent, "task").Id);

            child.Delegation.State = "review-needed";
            child.Delegation.Result = "Reasoning result available for lead verification.";
            store.Save(child, false);
            var completed = ManagedDelegationPolicy.Describe(reopened.LoadMetadata(child.Id, "p"), open: false);
            Assert.Equal("review-needed", completed.State);
            Assert.False(completed.BoardCompleted);
            Assert.Equal(child.Delegation.Result, completed.Result);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }
}
