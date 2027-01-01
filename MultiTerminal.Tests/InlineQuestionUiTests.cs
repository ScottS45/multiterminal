using System.Reflection;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;

namespace MultiTerminal.Tests;

[Collection("Conversation WebView")]
public sealed class InlineQuestionUiTests
{
    [Fact]
    public void NativeQuestionIsAnsweredInConversationAndPreservesDraft()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                string root = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                var project = new Project { Id = "inline-question-fixture", Name = "Fixture", Path = root };
                using var broker = new MessageBroker();
                var session = new ConversationSession { ProjectId = project.Id, WorkingDirectory = root, Provider = "codex" };
                using var lead = new ConversationDocument(broker, project, TerminalKind.Codex, saved: session);
                using var owner = new System.Windows.Forms.Form { Width = 1100, Height = 700, ShowInTaskbar = false };
                using var theme = new MultiTerminal.Docking.LiveDockTheme();
                using var dock = new WeifenLuo.WinFormsUI.Docking.DockPanel { Dock = System.Windows.Forms.DockStyle.Fill, Theme = theme };
                owner.Controls.Add(dock); owner.Show(); lead.Show(dock, WeifenLuo.WinFormsUI.Docking.DockState.Document);
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                void Pump(Func<bool> condition)
                {
                    var deadline = DateTime.UtcNow.AddSeconds(25);
                    while (!condition() && DateTime.UtcNow < deadline) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
                    Assert.True(condition(), "The inline question did not reach its expected state.");
                }
                Pump(() => (bool)typeof(ConversationDocument).GetField("_ready", flags).GetValue(lead));
                var web = (Microsoft.Web.WebView2.WinForms.WebView2)typeof(ConversationDocument).GetField("_webView", flags).GetValue(lead);
                string Evaluate(string script)
                {
                    var task = web.CoreWebView2.ExecuteScriptAsync(script);
                    Pump(() => task.IsCompleted); return task.GetAwaiter().GetResult();
                }
                Evaluate("window.captured=[];window.chrome.webview.postMessage=x=>window.captured.push(x);document.getElementById('prompt').value='draft remains';" +
                    "receive({type:'approval',data:{id:'q1',kind:'item/tool/requestUserInput',data:{questions:[{id:'choice',question:'Which route?',isOther:true,options:[{label:'One'},{label:'Two'}]},{id:'detail',question:'Details?',options:[]}]}}})");
                Pump(() => Evaluate("!!document.querySelector('#messages .inlineQuestion form')") == "true");
                Assert.Equal("false", Evaluate("document.getElementById('questionDialog').open"));
                Evaluate("document.querySelector('.inlineQuestion input[data-custom]').click();let c=document.querySelector('.inlineQuestion input[type=text]');c.value='Custom choice';document.querySelectorAll('.inlineQuestion input[type=text]')[1].value='More detail';document.querySelector('.inlineQuestion form').requestSubmit()");
                Assert.Contains("Custom choice", Evaluate("JSON.stringify(window.captured.find(x=>x.type==='answerQuestion'))"));
                Assert.Contains("More detail", Evaluate("JSON.stringify(window.captured.find(x=>x.type==='answerQuestion'))"));
                Assert.Equal("\"draft remains\"", Evaluate("document.getElementById('prompt').value"));
                Evaluate("receive({type:'questionAnswerFailed',data:{id:'q1',message:'Try again'}})");
                Assert.Equal("false", Evaluate("document.querySelector('.inlineQuestion button[type=submit]').disabled"));
                Evaluate("document.querySelector('.inlineQuestion form').requestSubmit();receive({type:'approvalResolved',data:{id:'q1'}})");
                Assert.Equal("true", Evaluate("document.querySelector('.inlineQuestion').textContent.includes('Custom choice')"));
                Assert.Equal("true", Evaluate("document.querySelector('.inlineQuestion').textContent.includes('Answers sent')"));
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.IsBackground = true; thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(100)), "Hidden inline question UI test timed out.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
