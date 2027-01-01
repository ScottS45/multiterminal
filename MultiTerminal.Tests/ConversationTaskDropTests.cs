using System;
using System.IO;
using System.Text.Json;
using System.Windows.Forms;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.TasksPanel;
using Xunit;

namespace MultiTerminal.Tests
{
    public sealed class ConversationTaskDropTests
    {
        [Theory]
        [InlineData("multiterminal-kanban", "card", "revision", true)]
        [InlineData("multiterminal-kanban", "other-card", "revision", false)]
        [InlineData("multiterminal-kanban", "card", "stale-revision", false)]
        [InlineData("multiterminal-kanban", "card", null, false)]
        [InlineData("external", "card", "revision", false)]
        public void Drop_MatchesOnlyTheActiveBoardPayload(string source, string taskId, string updatedAt, bool expected)
        {
            var data = new DataObject(DataFormats.UnicodeText, JsonSerializer.Serialize(new { source, taskId, updatedAt }));
            Assert.Equal(expected, TasksPanelControl.MatchesTaskDrag(data, "card", "revision"));
        }

        [Fact]
        public void Drop_AcceptsCurrentProjectCardAfterCompletedAssignment()
        {
            var task = Card("project", "todo");
            var prior = new KanbanTask { Id = "prior", ProjectId = "project", Status = "done" };
            ConversationDocument.ValidateDroppedTask(task, task.UpdatedAt.ToString("O"), "project", prior.Id, prior);
        }

        [Theory]
        [InlineData("different-project", "todo", false, null, true)]
        [InlineData("project", "in_progress", false, null, true)]
        [InlineData("project", "done", false, null, true)]
        [InlineData("project", "todo", true, null, true)]
        [InlineData("project", "todo", false, "in_progress", true)]
        [InlineData("project", "todo", false, null, false)]
        public void Drop_RejectsCardsThatCannotStart(string project, string status, bool quick, string priorStatus, bool current)
        {
            var task = Card(project, status);
            task.IsQuickTask = quick;
            var prior = priorStatus == null ? null : new KanbanTask { Id = "prior", ProjectId = "project", Status = priorStatus };
            string revision = (current ? task.UpdatedAt : task.UpdatedAt.AddSeconds(-1)).ToString("O");
            Assert.Throws<InvalidOperationException>(() =>
                ConversationDocument.ValidateDroppedTask(task, revision, "project", prior?.Id, prior));
        }

        [Fact]
        public void SwitchTask_ReleasesOldCardWithoutReleasingConversationAndRetainsHistory()
        {
            string path = Path.Combine(Path.GetTempPath(), "mt_drop_" + Guid.NewGuid().ToString("N"));
            var store = new ConversationStore(path);
            var session = new ConversationSession { ProjectId = "project", TaskId = "prior" };
            var ownership = store.AcquireOwnership(session);
            try
            {
                ownership.Add(store.AcquireTaskOwnership(session.ProjectId, "next"));
                store.ReleaseTaskOwnership(ownership, session.ProjectId, session.TaskId);
                using var prior = store.AcquireTaskOwnership(session.ProjectId, "prior");
                session.PreviousTaskIds.Add(session.TaskId);
                session.TaskId = "next";
                store.Save(session);

                Assert.Throws<InvalidOperationException>(() => store.AcquireTaskOwnership(session.ProjectId, "next"));
                Assert.Throws<InvalidOperationException>(() => store.AcquireOwnership(session));
                var reopened = Assert.Single(store.ListMetadata(session.ProjectId));
                Assert.Equal("next", reopened.TaskId);
                Assert.Equal("prior", Assert.Single(reopened.PreviousTaskIds));
            }
            finally
            {
                foreach (var handle in ownership) handle.Dispose();
                Directory.Delete(path, recursive: true);
            }
        }

        private static KanbanTask Card(string project, string status) =>
            new() { Id = "card", ProjectId = project, Status = status, UpdatedAt = DateTime.UtcNow };
    }
}
