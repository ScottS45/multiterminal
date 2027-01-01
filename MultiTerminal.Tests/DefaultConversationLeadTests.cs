using System.Reflection;
using System.Text.Json;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using MultiTerminal.Dialogs;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Services;
using MultiTerminal.Terminal;

namespace MultiTerminal.Tests;

public sealed class DefaultConversationLeadTests
{
    [Fact]
    public async Task NewConversationsUseTheSavedProjectLeadFromBothEntryPoints()
    {
        string state = Path.Combine(Path.GetTempPath(), "mt-default-lead-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(state);
        string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
                using var broker = new MessageBroker();
                using var database = new ProjectDatabase();
                var original = Project.Create("Fixture", state);
                database.SaveRichProject(original);
                using var saved = new ConversationDocument(broker, original, TerminalKind.Codex,
                    saved: new ConversationSession
                    {
                        ProjectId = original.Id, WorkingDirectory = state, ProfileId = "Bob",
                        Provider = "codex", Model = "previous-model", Effort = "high"
                    }, projectDatabase: database);
                using (var dialog = new EditProjectDialog(original.Id, database, TerminalTheme.Dark))
                {
                    var tabs = Assert.Single(dialog.Controls.OfType<TabControl>());
                    var agents = Assert.Single(tabs.TabPages.OfType<TabPage>(), tab => tab.Text == "Agents");
                    _ = tabs.Handle;
                    tabs.SelectedTab = agents;
                    var select = Assert.Single(agents.Controls.OfType<ComboBox>());
                    select.SelectedItem = Assert.Single(select.Items.Cast<object>(), item => item.ToString() == "Alice");
                    typeof(EditProjectDialog).GetMethod("SaveButton_Click", BindingFlags.Instance | BindingFlags.NonPublic)
                        .Invoke(dialog, new object[] { null, EventArgs.Empty });
                    Assert.Equal(DialogResult.OK, dialog.DialogResult);
                }
                Assert.Equal("Alice", database.GetRichProject(original.Id).TeamLead);

                const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
                var sessionField = typeof(ConversationDocument).GetField("_session", privateInstance);
                var buildNew = typeof(ConversationDocument).GetMethod("BuildNewConversation", privateInstance);
                ConversationSession Start(object message) => (ConversationSession)buildNew.Invoke(saved,
                    new object[] { JsonSerializer.SerializeToElement(message) });
                using var fresh = new ConversationDocument(broker, original, TerminalKind.Codex, projectDatabase: database);
                Assert.Equal("Alice", ((ConversationSession)sessionField.GetValue(fresh)).ProfileId);
                var shortcut = Start(new { type = "new" });
                Assert.Equal("Alice", shortcut.ProfileId);
                Assert.Null(shortcut.Model);
                Assert.Null(shortcut.Effort);
                Assert.Equal("Bob", ((ConversationSession)sessionField.GetValue(saved)).ProfileId);
                Assert.Equal("Bob", Start(new { profileId = "Bob" }).ProfileId);
                Assert.Null(Start(new { profileId = (string)null }).ProfileId);
                result.SetResult();
            }
            catch (Exception error) { result.SetException(error); }
            finally { Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", previous); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(20));
        ui.Join();
    }
}
