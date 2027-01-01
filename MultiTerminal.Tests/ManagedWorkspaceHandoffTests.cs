using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;

namespace MultiTerminal.Tests;

public class ManagedWorkspaceHandoffTests
{
    [Theory]
    [InlineData("codex")]
    [InlineData("local")]
    public void AttachedWorkerPublishesSavedResultAndLeadNotice(string provider)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                var project = new Project { Id = "workspace-fixture", Name = "Fixture", Path = root };
                using var broker = new MessageBroker();
                var leadSession = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "codex" };
                var workerSession = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = provider,
                    ProfileId = provider == "local" ? "local-qwen4" : "fixture-profile", LinkedTaskId = "missing-fixture-card", Delegation = new ManagedDelegation { ParentConversationId = leadSession.Id, AgentWorkspace = true, State = "running" } };
                workerSession.Messages.Add(new ConversationMessage { Role = "assistant", Text = "fixture result" });
                using var lead = new ConversationDocument(broker, project, TerminalKind.Codex, saved: leadSession);
                using var worker = new ConversationDocument(broker, project, provider == "codex" ? TerminalKind.Codex : TerminalKind.Local, saved: workerSession);
                lead.TrackWorkspaceWorker(worker, reveal: false);
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                var roster = (IEnumerable)typeof(ConversationDocument).GetMethod("WorkspaceRoster", flags).Invoke(lead, null);
                var rows = roster.Cast<object>().Select(item => JsonSerializer.SerializeToElement(item)).ToArray();
                var entry = Assert.Single(rows);
                Assert.Equal(workerSession.Id, entry.GetProperty("id").GetString());
                Assert.Equal(provider, entry.GetProperty("runtime").GetString());
                Assert.True(entry.GetProperty("managed").GetBoolean());
                ManagedDelegationNotice notice = null;
                worker.ManagedDelegationEnded += received => { notice = received; lead.ReceiveManagedDelegationNotice(received); };
                typeof(ConversationDocument).GetMethod("FinishManagedDelegation", flags).Invoke(worker, new object[] { true, null });
                Assert.NotNull(notice);
                Assert.Equal(leadSession.Id, notice.ParentConversationId);
                Assert.Equal(workerSession.Id, notice.ConversationId);
                var pending = (IEnumerable)typeof(ConversationDocument).GetField("_managedLeadNotices", flags).GetValue(lead);
                Assert.Same(notice, Assert.Single(pending.Cast<ManagedDelegationNotice>()));
                var saved = new ConversationStore(historyDatabase: broker.TaskDb).Load(workerSession.Id, project.Id);
                Assert.Equal("fixture result", saved.Delegation.Result);
                Assert.Equal("review-needed", saved.Delegation.State);
                var result = ManagedDelegationPolicy.Describe(saved, open: false);
                Assert.Equal("fixture result", result.Result);
                Assert.Equal(workerSession.Id, result.ConversationId);
                Assert.Equal("review-needed", result.State);
                Assert.Contains("get_delegation", notice.LeadInstruction);
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    [Fact]
    public void codexWorkerQuestionIsVisibleAndFailedAnswerCanBeRetried()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                var project = new Project { Id = "question-fixture", Name = "Fixture", Path = root };
                using var broker = new MessageBroker();
                var parent = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "codex" };
                var child = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "codex", ProfileId = "fixture-profile",
                    Delegation = new ManagedDelegation { ParentConversationId = parent.Id, AgentWorkspace = true, State = "running" } };
                using var lead = new ConversationDocument(broker, project, TerminalKind.Codex, saved: parent);
                using var worker = new ConversationDocument(broker, project, TerminalKind.Codex, saved: child);
                lead.TrackWorkspaceWorker(worker, reveal: false);
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                string error = null;
                Action<ConversationDocument, string, JsonElement> capture = (_, type, data) =>
                { if (type == "questionAnswerFailed") error = data.GetProperty("message").GetString(); };
                var output = typeof(ConversationDocument).GetField("WorkspaceOutput", flags);
                output.SetValue(worker, Delegate.Combine((Delegate)output.GetValue(worker), capture));
                typeof(ConversationDocument).GetMethod("HandleApproval", flags).Invoke(worker, new object[] {
                    JsonSerializer.SerializeToElement(7), "item/tool/requestUserInput",
                    JsonSerializer.SerializeToElement(new { questions = new[] { new { id = "q1", header = "Choice", isOther = true } } }) });
                var status = (string)typeof(ConversationDocument).GetMethod("WorkspaceWorkerStatus", flags).Invoke(lead, new object[] { child });
                Assert.Equal("waiting for approval", status);
                var approvals = (System.Collections.IDictionary)typeof(ConversationDocument).GetField("_approvals", flags).GetValue(worker);
                string requestId = Assert.Single(approvals.Keys.Cast<string>());
                var request = JsonSerializer.SerializeToElement(new { workerId = child.Id, id = requestId,
                    answers = new Dictionary<string, object> { ["q1"] = new { answers = new[] { "answer" } } } });
                var answer = (Task)typeof(ConversationDocument).GetMethod("AnswerWorkspaceWorkerApprovalAsync", flags).Invoke(lead, new object[] { request });
                answer.GetAwaiter().GetResult();
                Assert.Contains("disconnected", error, StringComparison.OrdinalIgnoreCase);
                Assert.True(approvals.Contains(requestId));
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void ManagedCodexAndLocalWorkersRenderCardsAndCodexQuestion()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                var project = new Project { Id = "render-fixture", Name = "Fixture", Path = root };
                using var broker = new MessageBroker();
                var parent = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "codex" };
                ConversationSession Child(string provider, string profile) => new() { ProjectId = project.Id, WorkingDirectory = root,
                    Provider = provider, ProfileId = profile, LinkedTaskId = "fixture-task", Delegation = new ManagedDelegation { ParentConversationId = parent.Id, AgentWorkspace = true, State = "running" } };
                var codex = Child("codex", "fixture-profile"); var local = Child("local", "local-qwen4");
                using var lead = new ConversationDocument(broker, project, TerminalKind.Codex, saved: parent);
                using var codexWorker = new ConversationDocument(broker, project, TerminalKind.Codex, saved: codex, taskPrompt: "fixture");
                using var localWorker = new ConversationDocument(broker, project, TerminalKind.Local, saved: local, taskPrompt: "fixture");
                using var owner = new System.Windows.Forms.Form { Width = 1100, Height = 700, ShowInTaskbar = false };
                using var theme = new MultiTerminal.Docking.LiveDockTheme();
                using var dock = new WeifenLuo.WinFormsUI.Docking.DockPanel { Dock = System.Windows.Forms.DockStyle.Fill, Theme = theme };
                owner.Controls.Add(dock); owner.Show(); lead.Show(dock, WeifenLuo.WinFormsUI.Docking.DockState.Document);
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                void Pump(Func<bool> condition, int milliseconds = 25000)
                {
                    var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
                    while (!condition() && DateTime.UtcNow < deadline) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
                    Assert.True(condition(), "The workspace did not reach its expected state.");
                }
                Pump(() => (bool)typeof(ConversationDocument).GetField("_ready", flags).GetValue(lead));
                lead.TrackWorkspaceWorker(codexWorker, reveal: true);
                lead.TrackWorkspaceWorker(localWorker, reveal: true);
                var web = (Microsoft.Web.WebView2.WinForms.WebView2)typeof(ConversationDocument).GetField("_webView", flags).GetValue(lead);
                string Evaluate(string script)
                {
                    var task = web.CoreWebView2.ExecuteScriptAsync(script);
                    Pump(() => task.IsCompleted);
                    return task.GetAwaiter().GetResult();
                }
                Pump(() => Evaluate("document.querySelectorAll('.helperPane').length") == "2");
                Assert.Equal("1", Evaluate("document.querySelectorAll('.helperPane[data-helper-id=\"" + codex.Id + "\"]').length"));
                Assert.Equal("1", Evaluate("document.querySelectorAll('.helperPane[data-helper-id=\"" + local.Id + "\"]').length"));
                typeof(ConversationDocument).GetMethod("HandleApproval", flags).Invoke(codexWorker, new object[] {
                    JsonSerializer.SerializeToElement(7), "item/tool/requestUserInput",
                    JsonSerializer.SerializeToElement(new { questions = new[] { new { id = "q1", question = "Fixture question?", isOther = true } } }) });
                Pump(() => Evaluate("document.querySelectorAll('.workspaceApprovals form input').length") == "1");
                Assert.Contains("Fixture question?", Evaluate("document.querySelector('.workspaceApprovals').textContent"));
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(50)), "Hidden workspace renderer test timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Theory]
    [InlineData("codex")]
    [InlineData("local")]
    public void CompletedWorkerWakesLeadThroughRealConversationSendPath(string provider)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                string receipt = Path.Combine(root, "fake-turn-" + provider + ".json");
                Environment.SetEnvironmentVariable("MT_FAKE_RECEIPT", receipt);
                string fake = @"C:\Sample\AI Tools\evaluations\managed-workspace-check\fake-server\bin\Debug\net10.0\FakeCodex.exe";
                Assert.True(File.Exists(fake));
                string adapter = Path.Combine(MultiTerminal.Services.CodexEdition.RoamingRoot, "multiterminal", "mcp", "index.js");
                Directory.CreateDirectory(Path.GetDirectoryName(adapter)); File.WriteAllText(adapter, "// test fixture");
                MultiTerminal.Services.SettingsService.Default.SetCodexBinaryPath(fake);
                var project = new Project { Id = "wake-fixture", Name = "Fixture", Path = root };
                using var broker = new MessageBroker();
                var parent = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "codex" };
                var child = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = provider, ProfileId = provider == "local" ? "local-qwen4" : "fixture-profile",
                    LinkedTaskId = "fixture-task", Delegation = new ManagedDelegation { ParentConversationId = parent.Id, AgentWorkspace = true, State = "running" } };
                child.Messages.Add(new ConversationMessage { Role = "assistant", Text = "fixture result" });
                using var lead = new ConversationDocument(broker, project, TerminalKind.Codex, saved: parent);
                using var worker = new ConversationDocument(broker, project, provider == "codex" ? TerminalKind.Codex : TerminalKind.Local, saved: child);
                _ = lead.Handle;
                lead.TrackWorkspaceWorker(worker, reveal: false);
                worker.ManagedDelegationEnded += lead.ReceiveManagedDelegationNotice;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(ConversationDocument).GetMethod("FinishManagedDelegation", flags).Invoke(worker, new object[] { true, null });
                var deadline = DateTime.UtcNow.AddSeconds(25);
                while (!File.Exists(receipt) && DateTime.UtcNow < deadline) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
                Assert.True(File.Exists(receipt), "Lead did not submit a wake turn to the synthetic local app-server.");
                using var request = JsonDocument.Parse(File.ReadAllText(receipt));
                string text = request.RootElement.GetProperty("input")[0].GetProperty("text").GetString();
                Assert.Contains(child.Id, text);
                Assert.Contains("get_delegation", text);
                var saved = new ConversationStore(historyDatabase: broker.TaskDb).Load(child.Id, project.Id);
                Assert.Equal("fixture result", ManagedDelegationPolicy.Describe(saved, open: false).Result);
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(40)), "Hidden lead wake test timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

}
