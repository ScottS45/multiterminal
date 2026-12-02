using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using MultiTerminal.AttentionPanel;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;

namespace MultiTerminal.Tests;

public class AttentionPanelTests
{
    [Fact]
    public void NativeApprovalIsPrioritizedAndClearedWhenResolved()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            string state = Path.Combine(Path.GetTempPath(), "mt-attention-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(state);
            string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
            string priorDb = Environment.GetEnvironmentVariable("MULTITERMINAL_TEST_DB");
            Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", Path.Combine(state, "tasks.db"));
            try
            {
                using var broker = new MessageBroker();
                var saved = new ConversationSession { ProjectId = "fixture", ProjectName = "Fixture", ThreadId = "root",
                    WorkingDirectory = state, Title = "Lead", Model = "model", Effort = "high" };
                using var view = new ConversationDocument(broker, new Project { Id = "fixture", Name = "Fixture", Path = state }, TerminalKind.Codex, saved: saved);
                using var panel = new AttentionPanelDocument();
                var flags = BindingFlags.NonPublic | BindingFlags.Instance;
                var approval = typeof(ConversationDocument).GetMethod("HandleApproval", flags);
                var notify = typeof(ConversationDocument).GetMethod("HandleNotification", flags);
                approval.Invoke(view, new object[] { JsonSerializer.SerializeToElement(1), "item/tool/requestUserInput",
                    JsonSerializer.SerializeToElement(new { threadId = "root", questions = Array.Empty<object>() }) });
                panel.UpdateConversations(new[] { view });
                var list = Assert.Single(panel.Controls.OfType<ListView>());
                Assert.Single(list.Items.Cast<ListViewItem>());
                Assert.Equal("Waiting for user input", list.Items[0].SubItems[1].Text);
                notify.Invoke(view, new object[] { "serverRequest/resolved", JsonSerializer.SerializeToElement(new { requestId = 1 }) });
                panel.UpdateConversations(new[] { view });
                Assert.Equal("Idle", list.Items[0].SubItems[1].Text);
                notify.Invoke(view, new object[] { "thread/started", JsonSerializer.SerializeToElement(new
                    { thread = new { id = "helper", parentThreadId = "root", agentNickname = "Worker" } }) });
                notify.Invoke(view, new object[] { "thread/status/changed", JsonSerializer.SerializeToElement(new
                    { threadId = "helper", status = new { type = "active", activeFlags = new[] { "waitingOnApproval" } } }) });
                panel.UpdateConversations(new[] { view });
                Assert.Single(list.Groups.Cast<ListViewGroup>());
                Assert.Equal(2, list.Items.Count);
                Assert.Equal("waiting for approval", list.Items[0].SubItems[1].Text);
                string activated = null;
                panel.ActivateRequested += (conversation, helperId) => { Assert.Same(view, conversation); activated = helperId; };
                panel.Opacity = 0;
                panel.Show();
                list.Items[0].Selected = true;
                panel.UpdateConversations(new[] { view });
                Assert.Single(list.SelectedItems.Cast<ListViewItem>());
                typeof(Control).GetMethod("OnKeyDown", flags).Invoke(list, new object[] { new KeyEventArgs(Keys.Enter) });
                Assert.Equal("helper", activated);
            }
            catch (Exception error) { failure = error; }
            finally
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", previous);
                Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", priorDb);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
