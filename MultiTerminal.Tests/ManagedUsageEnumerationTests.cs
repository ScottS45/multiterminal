using System;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using MultiTerminal.API.Controllers;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Models;
using MultiTerminal.MCPServer.Services;
using Xunit;

namespace MultiTerminal.Tests
{
    public class ManagedUsageEnumerationTests
    {
        private static JsonElement Body(IActionResult result) =>
            JsonSerializer.SerializeToElement(Assert.IsAssignableFrom<ObjectResult>(result).Value,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));

        private static int Status(IActionResult result) =>
            Assert.IsAssignableFrom<ObjectResult>(result).StatusCode.GetValueOrDefault();

        [Fact]
        public async Task Invalid_parent_scope_is_rejected_before_MainForm_dispatch()
        {
            bool called = false;
            var controller = new ProjectOpenController(new ProjectOpenService
            {
                OnManagedUsageRequested = (_, _, _, _) =>
                {
                    called = true;
                    return Task.FromResult<ManagedUsageEnumeration>(null);
                },
            });

            var response = await controller.ManagedUsage("project-a", "not-a-conversation", 100, "nonce");

            Assert.Equal(400, Status(response));
            Assert.False(called);
        }

        [Fact]
        public async Task Missing_parent_nonce_is_rejected_before_MainForm_dispatch()
        {
            bool called = false;
            var controller = new ProjectOpenController(new ProjectOpenService
            {
                OnManagedUsageRequested = (_, _, _, _) =>
                {
                    called = true;
                    return Task.FromResult<ManagedUsageEnumeration>(null);
                },
            });

            var response = await controller.ManagedUsage("project-a", "0123456789abcdef0123456789abcdef", 100, null);

            Assert.Equal(403, Status(response));
            Assert.False(called);
        }

        [Fact]
        public async Task Enumeration_rejects_unbounded_limit_and_passes_the_bounded_scope()
        {
            string seenProject = null, seenParent = null, seenNonce = null;
            int seenLimit = 0;
            var item = new ManagedUsageSession("child-session", "child-card", "codex", "profile-a", "provider-session",
                "in_progress", "matched");
            var answer = new ManagedUsageEnumeration(200, "project-a", "0123456789abcdef0123456789abcdef", "parent-card",
                "in_progress", "matched-current-window", 100, true, "complete-readable-metadata", Array.Empty<string>(), new[] { item });
            var controller = new ProjectOpenController(new ProjectOpenService
            {
                OnManagedUsageRequested = (project, parent, nonce, limit) =>
                {
                    seenProject = project;
                    seenParent = parent;
                    seenNonce = nonce;
                    seenLimit = limit;
                    return Task.FromResult(answer);
                },
            });

            Assert.Equal(400, Status(await controller.ManagedUsage("project-a", answer.ParentConversationId, 101, "nonce")));
            Assert.Null(seenProject);

            var response = await controller.ManagedUsage("project-a", answer.ParentConversationId, 100, "nonce");
            Assert.Equal(200, Status(response));
            Assert.Equal("project-a", seenProject);
            Assert.Equal(answer.ParentConversationId, seenParent);
            Assert.Equal("nonce", seenNonce);
            Assert.Equal(100, seenLimit);
            var body = Body(response);
            Assert.True(body.GetProperty("complete").GetBoolean());
            Assert.Equal("complete-readable-metadata", body.GetProperty("completeness").GetString());
            var entry = Assert.Single(body.GetProperty("items").EnumerateArray());
            Assert.Equal("child-card", entry.GetProperty("taskId").GetString());
            Assert.Equal("codex", entry.GetProperty("provider").GetString());
            Assert.DoesNotContain("result", body.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("token", body.ToString(), StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Enumeration_builder_filters_scope_caps_rows_and_labels_missing_card_joins()
        {
            const string parentId = "0123456789abcdef0123456789abcdef";
            var parentTask = new KanbanTask { Id = "parent-card", ProjectId = "project-a", Status = "in_progress" };
            var childTask = new KanbanTask { Id = "child-card", ProjectId = "project-a", Status = "done" };
            var sessions = new[]
            {
                new ConversationSession
                {
                    Id = "11111111111111111111111111111111", ProjectId = "project-a", TaskId = "child-card",
                    Provider = "codex", ProfileId = "profile-a", ThreadId = "thread-a", UpdatedUtc = DateTime.UtcNow,
                    Delegation = new ManagedDelegation { ParentConversationId = parentId },
                },
                new ConversationSession
                {
                    Id = "22222222222222222222222222222222", ProjectId = "project-a", TaskId = "missing-card",
                    Provider = "antigravity", ProfileId = "profile-b", ThreadId = "session-b", UpdatedUtc = DateTime.UtcNow.AddMinutes(-1),
                    Delegation = new ManagedDelegation { ParentConversationId = parentId },
                },
                new ConversationSession
                {
                    Id = "33333333333333333333333333333333", ProjectId = "project-a", TaskId = "other-card",
                    Delegation = new ManagedDelegation { ParentConversationId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" },
                },
                new ConversationSession
                {
                    Id = "44444444444444444444444444444444", ProjectId = "project-b", TaskId = "foreign-card",
                    Delegation = new ManagedDelegation { ParentConversationId = parentId },
                },
            };

            var result = ManagedUsageEnumerationBuilder.Build("project-a", parentId, "parent-card", parentTask,
                sessions, sourceWindowCapped: false, limit: 1,
                taskId => taskId == childTask.Id ? childTask : null);

            Assert.False(result.Complete);
            Assert.Equal("unknown-or-truncated", result.Completeness);
            Assert.Contains("result-limit-capped", result.UnknownReasons);
            var selected = Assert.Single(result.Items);
            Assert.Equal("11111111111111111111111111111111", selected.ConversationId);
            Assert.Equal("codex", selected.Provider);
            Assert.Equal("thread-a", selected.ProviderSessionId);
            Assert.Equal("matched", selected.CardJoin);
        }

        [Fact]
        public void Missing_child_card_join_is_explicitly_unknown()
        {
            const string parentId = "0123456789abcdef0123456789abcdef";
            var session = new ConversationSession
            {
                Id = "11111111111111111111111111111111", ProjectId = "project-a", TaskId = "missing-card",
                Delegation = new ManagedDelegation { ParentConversationId = parentId },
            };
            var result = ManagedUsageEnumerationBuilder.Build("project-a", parentId, "parent-card",
                new KanbanTask { Id = "parent-card", ProjectId = "project-a" }, new[] { session }, false, 100, _ => null);

            Assert.False(result.Complete);
            Assert.Contains("child-card-join-unavailable", result.UnknownReasons);
            var item = Assert.Single(result.Items);
            Assert.Equal("unknown", item.CardJoin);
            Assert.Null(item.TaskId);
        }

        [Fact]
        public void Parent_card_id_is_omitted_when_its_project_join_is_unknown()
        {
            const string parentId = "0123456789abcdef0123456789abcdef";
            var result = ManagedUsageEnumerationBuilder.Build("project-a", parentId, "foreign-parent-card",
                new KanbanTask { Id = "foreign-parent-card", ProjectId = "project-b" }, Array.Empty<ConversationSession>(), false, 100, _ => null);

            Assert.False(result.Complete);
            Assert.Null(result.ParentTaskId);
            Assert.Contains("parent-active-card-unavailable", result.UnknownReasons);
        }

        [Fact]
        public void Enumeration_route_is_sibling_of_existing_delegation_get_route()
        {
            string[] routes = typeof(ProjectOpenController)
                .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .SelectMany(method => method.GetCustomAttributes<HttpGetAttribute>())
                .Select(attribute => attribute.Template)
                .ToArray();

            Assert.Contains("{projectId}/delegations", routes);
            Assert.Contains("{projectId}/delegations/{conversationId}", routes);
            Assert.NotNull(typeof(ProjectOpenController).GetCustomAttribute<LocalProjectControlAttribute>());
        }
    }
}
