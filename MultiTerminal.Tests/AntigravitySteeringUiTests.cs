using System.Reflection;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;

namespace MultiTerminal.Tests;

[Collection("Conversation WebView")]
public sealed class AntigravitySteeringUiTests
{
    [Theory]
    [InlineData("delayed", false)]
    [InlineData("delayed-reject", true)]
    public void SubmittedSteerAppearsAndClearsBeforeProviderCompletes(string instruction, bool rejected)
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                string agentDir = Path.Combine(root, "agent-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(Path.Combine(agentDir, "acp"), AntigravitySteeringTests.AgentScript);
                string node = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "nodejs", "node.exe");
                using var client = new AntigravityConversationClient(agentDir, executable: node);
                using var broker = new MessageBroker();
                var project = new Project { Id = "agy-steer-fixture", Name = "Fixture", Path = root };
                var session = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "antigravity", ThreadId = "session-1" };
                using var lead = new ConversationDocument(broker, project, TerminalKind.Antigravity, saved: session);
                using var owner = new System.Windows.Forms.Form { Width = 1100, Height = 700, ShowInTaskbar = false };
                using var theme = new MultiTerminal.Docking.LiveDockTheme();
                using var dock = new WeifenLuo.WinFormsUI.Docking.DockPanel { Dock = System.Windows.Forms.DockStyle.Fill, Theme = theme };
                owner.Controls.Add(dock); owner.Show(); lead.Show(dock, WeifenLuo.WinFormsUI.Docking.DockState.Document);
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                void Pump(Func<bool> condition)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(25);
                    while (!condition() && DateTime.UtcNow < deadline) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
                    Assert.True(condition(), "The conversation did not reach its expected state.");
                }
                Pump(() => (bool)typeof(ConversationDocument).GetField("_ready", flags).GetValue(lead));
                var open = client.OpenAsync(agentDir, null, null, [], false, CancellationToken.None);
                Pump(() => open.IsCompleted); open.GetAwaiter().GetResult();
                var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                client.Notification += (method, _) => { if (method == "item/agentMessage/delta") first.TrySetResult(); };
                var primary = client.SendAsync("original", null, [], "turn-1");
                Pump(() => first.Task.IsCompleted);
                typeof(ConversationDocument).GetField("_antigravity", flags).SetValue(lead, client);
                typeof(ConversationDocument).GetField("_working", flags).SetValue(lead, true);
                typeof(ConversationDocument).GetField("_turnId", flags).SetValue(lead, "turn-1");
                typeof(ConversationDocument).GetMethod("SetStatus", flags).Invoke(lead, ["Working"]);
                var web = (Microsoft.Web.WebView2.WinForms.WebView2)typeof(ConversationDocument).GetField("_webView", flags).GetValue(lead);
                string Evaluate(string script)
                {
                    var task = web.CoreWebView2.ExecuteScriptAsync(script);
                    Pump(() => task.IsCompleted); return task.GetAwaiter().GetResult();
                }
                Evaluate("document.getElementById('prompt').value=" + System.Text.Json.JsonSerializer.Serialize(instruction) + ";document.getElementById('send').click()");
                Pump(() => session.Messages.Any(message => message.Role == "user" && message.Text == instruction));
                Pump(() => Evaluate("document.getElementById('prompt').value") == "\"\"");
                Pump(() => Evaluate("document.getElementById('messages').textContent.includes(" + System.Text.Json.JsonSerializer.Serialize(instruction) + ")") == "true");
                Assert.False(primary.IsCompleted);
                File.WriteAllText(Path.Combine(agentDir, "release"), "");
                Pump(() => primary.IsCompleted);
                Assert.Equal("end_turn", primary.GetAwaiter().GetResult());
                if (rejected)
                {
                    Pump(() => session.Messages.Any(message => message.Role == "system" && message.Text.Contains("not confirmed")));
                    Pump(() => Evaluate("document.getElementById('error').textContent.includes('not confirmed')") == "true");
                }
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(100)), "Hidden steering UI test timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
