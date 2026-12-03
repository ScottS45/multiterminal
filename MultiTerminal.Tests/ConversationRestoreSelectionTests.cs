using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using MultiTerminal;
using MultiTerminal.Conversation;
using MultiTerminal.Dialogs;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.Terminal;

namespace MultiTerminal.Tests;

public class ConversationRestoreSelectionTests
{
    [Fact]
    public void LockResolverMatchesConversationThreadOrProjectTaskIdentity()
    {
        var owner = new ConversationSession
        {
            ProjectId = "one", ProfileId = "Morgan", ThreadId = "native-thread", TaskId = "task"
        };
        var requested = new ConversationSession { ProjectId = "two", ProfileId = "Morgan", TaskId = "task" };

        Assert.False(ConversationDocument.SharesOwnership(owner, requested));
        requested.ThreadId = owner.ThreadId;
        Assert.True(ConversationDocument.SharesOwnership(owner, requested));
        requested.Provider = "other";
        Assert.False(ConversationDocument.SharesOwnership(owner, requested));
        requested.ProjectId = owner.ProjectId;
        Assert.True(ConversationDocument.SharesOwnership(owner, requested));
        requested.TaskId = null;
        requested.Id = owner.Id;
        Assert.True(ConversationDocument.SharesOwnership(owner, requested));
    }

    [Fact]
    public void DesktopHistoryUsesTheMostSpecificRegisteredProject()
    {
        var project = new MultiTerminal.Models.Project { Id = "one", Path = @"C:\Work\Project", SourcePath = @"D:\Source\Project" };
        var nested = new MultiTerminal.Models.Project { Id = "two", Path = @"C:\Work\Project\Nested" };
        using var history = new NativeCodexHistory(project, new[] { project, nested });

        Assert.True(history.BelongsToProject(@"c:\work\project\subfolder"));
        Assert.True(history.BelongsToProject(@"D:\Source\Project"));
        Assert.False(history.BelongsToProject(@"C:\Work\Project\Nested\code"));
        Assert.False(history.BelongsToProject(@"C:\Work\ProjectOther"));
        Assert.False(history.BelongsToProject(@"\\server\share\Project"));
        var chat = JsonSerializer.SerializeToElement(new
        {
            id = Guid.NewGuid().ToString("D"), cwd = project.Path, originator = "Codex Desktop", name = "Old conversation"
        });
        Assert.Equal("Old conversation", history.ParseChat(chat, archived: false).Title);
        var helper = JsonSerializer.SerializeToElement(new
        {
            id = Guid.NewGuid().ToString("D"), cwd = project.Path, originator = "Codex Desktop", threadSource = "subagent"
        });
        Assert.Null(history.ParseChat(helper, archived: false));
    }

    [Fact]
    public void DesktopHistoryOrdersMessagesAndLeavesOriginalImagesInTheNativeThread()
    {
        using var page = JsonDocument.Parse("""
            {
              "data": [
                {"id":"new","items":[{"id":"a","type":"agentMessage","text":"Second answer"}]},
                {"id":"old","items":[
                  {"id":"a","type":"userMessage","content":[{"type":"text","text":"Question"},{"type":"localImage","path":"private.png"}]},
                  {"id":"b","type":"commandExecution","command":"irrelevant"},
                  {"id":"c","type":"agentMessage","text":"First answer"}
                ]}
              ]
            }
            """);
        var messages = NativeCodexHistory.ReadMessages(page.RootElement, DateTime.UnixEpoch);
        Assert.Equal(new[] { "old:a", "old:c", "new:a" }, messages.Select(message => message.Id));
        Assert.Equal("Question\n[Image in the original Codex chat]", messages[0].Text);
        Assert.DoesNotContain("private.png", messages[0].Text);
    }

    [Fact]
    public void SessionsSharingAProfileHaveIndependentNames()
    {
        var first = new ConversationSession { ProjectId = "project-one", ProfileId = "Morgan" };
        var second = new ConversationSession { ProjectId = "project-two", ProfileId = "Morgan", RegisteredIdentity = "Morgan" };
        var tasks = new[] { new KanbanTask { ProjectId = first.ProjectId, Assignee = "Morgan", Status = "in_progress" } };

        Assert.Equal(first.RegistrationName, ConversationDocument.ResolveRegistrationIdentity(first, tasks));
        Assert.Equal(second.RegistrationName, ConversationDocument.ResolveRegistrationIdentity(second, tasks));
        Assert.NotEqual(first.RegistrationName, second.RegistrationName);
        first.ProfileId = "Pascal";
        Assert.Equal(first.RegistrationName, ConversationDocument.ResolveRegistrationIdentity(first, tasks));
        Assert.Equal("Morgan", second.ProfileId);
    }

    [Fact]
    public void RestoredLegacyNameIsPreservedForUnfinishedWorkInItsProject()
    {
        var session = new ConversationSession { ProjectId = "project-one", RegisteredIdentity = "Morgan" };
        var task = new KanbanTask { ProjectId = session.ProjectId, Assignee = "Morgan", Status = "in_progress", SubStatus = "paused" };
        Assert.Equal("Morgan", ConversationDocument.ResolveRegistrationIdentity(session, new[] { task }));
        task.Status = "done";
        Assert.Equal(session.RegistrationName, ConversationDocument.ResolveRegistrationIdentity(session, new[] { task }));
        session.TaskId = task.Id;
        Assert.Equal("Morgan", ConversationDocument.ResolveRegistrationIdentity(session, new[] { task }));
    }

    [Fact]
    public void OnlySelectedConversationsAreRestored()
    {
        Assert.True(MainForm.ShouldRestoreConversation(null, "legacy"));
        Assert.False(MainForm.ShouldRestoreConversation(new HashSet<string>(), "skipped"));
        var selected = new HashSet<string> { "chosen" };
        Assert.True(MainForm.ShouldRestoreConversation(selected, "chosen"));
        Assert.False(MainForm.ShouldRestoreConversation(selected, "other"));
    }

    [Fact]
    public void RestorePickerPreservesSelectedSessionMetadata()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var original = new ConversationSession { Id = "original", ProjectId = "project", ThreadId = "native",
                    TaskId = "task", Model = "model", Effort = "high", WorkingDirectory = @"C:\fixture\subfolder" };
                original.TokenUsage["helper"] = JsonSerializer.SerializeToElement(new { last = new { totalTokens = 98 }, modelContextWindow = 100 });
                original.TokenUsage["native"] = JsonSerializer.SerializeToElement(new
                {
                    last = new { totalTokens = 845 }, total = new { totalTokens = 15000 }, modelContextWindow = 1000
                });
                var other = new ConversationSession { Id = "other", ProjectId = "other-project", ThreadId = "old" };
                other.TokenUsage["old"] = JsonSerializer.SerializeToElement(new { total = new { totalTokens = 100 } });
                var malformed = new ConversationSession { Id = "bad", ProjectId = "other-project", ThreadId = "bad-data" };
                malformed.TokenUsage["bad-data"] = JsonSerializer.SerializeToElement(new { last = new { totalTokens = "unknown" }, modelContextWindow = 100 });
                var theme = TerminalTheme.Dark;
                using var dialog = new ConversationSelectionDialog("Restore", new[] { original, other, malformed }, true, theme);
                var list = dialog.Controls.OfType<CheckedListBox>().Single();
                Assert.Equal(theme.ToolbarBackground, dialog.BackColor);
                Assert.Equal(theme.Background, list.BackColor);
                Assert.Equal(theme.Foreground, list.ForeColor);
                Assert.StartsWith("Context 85%", list.Items[0].ToString());
                Assert.StartsWith("Context —", list.Items[1].ToString());
                Assert.StartsWith("Context —", list.Items[2].ToString());
                list.SetItemChecked(1, false);
                list.SetItemChecked(2, false);
                var selected = Assert.Single(dialog.Selected);
                Assert.Same(original, selected);
                Assert.Equal("native", selected.ThreadId);
                Assert.Equal("project", selected.ProjectId);
                Assert.Equal("task", selected.TaskId);
                Assert.Equal("model", selected.Model);
                Assert.Equal("high", selected.Effort);
                Assert.Equal(@"C:\fixture\subfolder", selected.WorkingDirectory);
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void ProjectChooserOpensTheMatchingSavedConversationWithAnotherAlreadyOpen()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var open = new ConversationSession { Title = "Current work", ThreadId = "current" };
                var archived = new ConversationSession { Title = "Invoice findings", ThreadId = "original-native" };
                using var dialog = new ConversationSelectionDialog("Project conversations",
                    new[] { open, archived }, false, openIds: new HashSet<string> { open.Id })
                { Opacity = 0, ShowInTaskbar = false };
                dialog.Show();
                var list = dialog.Controls.OfType<ListBox>().Single();
                Assert.StartsWith("Open", list.Items[0].ToString());
                dialog.Controls.OfType<TextBox>().Single().Text = "invoice";
                Assert.Contains("Invoice findings", Assert.Single(list.Items.Cast<object>()).ToString());
                dialog.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>()
                    .Single(button => button.Text == "Open selected").PerformClick();
                Assert.Same(archived, dialog.LaunchSelection);
                Assert.Equal("original-native", dialog.LaunchSelection.ThreadId);
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void LaunchPickerContinuesMostRecentWithoutChangingIdentity()
    {
        Exception failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var latest = new ConversationSession { Id = "latest", ProjectId = "project", ThreadId = "original-native" };
                var theme = TerminalTheme.Light;
                using var dialog = new ConversationSelectionDialog("Launch", new[] { latest }, false, theme) { Opacity = 0, ShowInTaskbar = false };
                dialog.Show();
                Assert.StartsWith("Context —", dialog.Controls.OfType<ListBox>().Single().Items[0].ToString());
                var button = dialog.Controls.OfType<FlowLayoutPanel>().Single().Controls.OfType<Button>()
                    .Single(item => item.Text == "Continue latest");
                Assert.Equal(theme.Background, button.BackColor);
                Assert.Equal(theme.Foreground, button.ForeColor);
                button.PerformClick();
                Assert.Equal(DialogResult.OK, dialog.DialogResult);
                Assert.Same(latest, dialog.LaunchSelection);
                Assert.Equal("original-native", dialog.LaunchSelection.ThreadId);
            }
            catch (Exception error) { failure = error; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
