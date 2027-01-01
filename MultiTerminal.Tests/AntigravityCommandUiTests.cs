using System.Reflection;
using System.Text.Json;
using System.Threading;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;

namespace MultiTerminal.Tests;

public sealed class AntigravityCommandUiTests
{
    [Fact]
    public void AdvertisedCommandsAppearAndSlashPromptsRemainWithAntigravity()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                var project = new Project { Id = "agy-command-fixture", Name = "Fixture", Path = root };
                using var broker = new MessageBroker();
                var session = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "antigravity" };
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
                var web = (Microsoft.Web.WebView2.WinForms.WebView2)typeof(ConversationDocument).GetField("_webView", flags).GetValue(lead);
                string Evaluate(string script)
                {
                    var task = web.CoreWebView2.ExecuteScriptAsync(script);
                    Pump(() => task.IsCompleted); return task.GetAwaiter().GetResult();
                }
                Evaluate("receive({type:'antigravityCatalog',data:{models:[],efforts:[],commands:[{name:'plan',description:'Plan work',hint:'task'},{name:'review',description:'Review work'}]}})");
                Evaluate("document.getElementById('prompt').value='/pl';document.getElementById('prompt').dispatchEvent(new Event('input',{bubbles:true}))");
                Assert.Contains("/plan", Evaluate("document.getElementById('conversationSlashMenu').textContent"));
                Assert.Equal("false", Evaluate("conversationCommands.submit('/plan sample task')"));
                Assert.Equal("false", Evaluate("conversationCommands.submit('/goal sample task')"));
                Assert.Equal("false", Evaluate("conversationCommands.submit('/status')"));
                Evaluate("receive({type:'antigravityCatalog',data:{models:[],efforts:[],commands:[{name:'review',description:'Review work'}]}})");
                Assert.Equal("true", Evaluate("document.getElementById('conversationSlashMenu').hidden"));
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(40)), "Hidden Antigravity command UI test timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
