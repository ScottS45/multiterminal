using System.Reflection;
using System.Text.Json;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public sealed class ConcurrentLeadProfileTests
{
    [Theory]
    [InlineData("Morgan")]
    [InlineData("Hephaestus")]
    public async Task SharedProfileKeepsThreeSimultaneousProjectsIndependent(string profile)
    {
        string state = Path.Combine(Path.GetTempPath(), "mt-shared-lead-" + Guid.NewGuid().ToString("N"));
        string priorState = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
        string priorMode = Environment.GetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE");
        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ui = new Thread(() =>
        {
            try
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
                Environment.SetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE", "off");
                Directory.CreateDirectory(state);
                VerifyIndependentProjects(state, profile);
                result.SetResult();
            }
            catch (Exception error) { result.SetException(error); }
            finally
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", priorState);
                Environment.SetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE", priorMode);
            }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        await result.Task.WaitAsync(TimeSpan.FromSeconds(25));
        ui.Join();
    }

    // Exercise the production broker and conversation handlers with interleaved native fixture events.
    private static void VerifyIndependentProjects(string state, string profile)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Type viewType = typeof(ConversationDocument);
        var register = viewType.GetMethod("RegisterIdentity", flags);
        var notify = viewType.GetMethod("HandleNotification", flags);
        var scope = viewType.GetMethod("MemoryProjectWorkspace", flags);
        using var broker = new MessageBroker();
        Assert.True(broker.CreateProfile(profile, profile, null, "Lead fixture", null, null, null, isTeamLead: true).Success);
        int originalProfiles = broker.ListProfiles().Profiles.Count;

        Project MakeProject(string name)
        {
            string directory = Path.Combine(state, name);
            Directory.CreateDirectory(directory);
            return Project.Create(name, directory);
        }

        var projects = new[] { MakeProject("GreatBuns"), MakeProject("Palmwood"), MakeProject("ProfitOptimizer") };
        var views = projects.Select(project => new ConversationDocument(broker, project, TerminalKind.Codex, profile)).ToArray();
        try
        {
            var sessions = views.Select(view => (ConversationSession)viewType.GetField("_session", flags).GetValue(view)).ToArray();
            var helpers = views.Select(_ => Guid.NewGuid().ToString("D")).ToArray();
            var routes = new string[views.Length];
            var tasks = new string[views.Length];
            for (int i = 0; i < views.Length; i++)
            {
                var session = sessions[i];
                session.ThreadId = Guid.NewGuid().ToString("D");
                session.AutoCheckpoint = false;
                var environment = (Dictionary<string, string>)register.Invoke(views[i], null);
                routes[i] = environment["MULTITERMINAL_NAME"];
                Assert.Equal(session.RegistrationName, routes[i]);
                Assert.Equal(projects[i].Id, environment["MULTITERMINAL_PROJECT_ID"]);
                Assert.Equal(projects[i].Path, scope.Invoke(views[i], null));
                Assert.Equal(profile, session.ProfileId);
                var task = broker.CreateTask("Verify fixture", projects[i].Name, "User", "todo", "normal", projects[i].Id);
                Assert.True(task.Success);
                tasks[i] = task.TaskId;
                Assert.True(broker.ClaimTask(tasks[i], routes[i], expectedProjectId: projects[i].Id).Success);
                var verified = (HashSet<string>)viewType.GetField("_verifiedHelperIds", flags).GetValue(views[i]);
                verified.Add(helpers[i]);
            }

            Assert.Equal(views.Length, routes.Distinct().Count());
            Assert.Equal(originalProfiles, broker.ListProfiles().Profiles.Count);
            Assert.All(routes, route => Assert.False(broker.GetProfile(route).Success));

            void Notify(ConversationDocument view, string method, object data) =>
                notify.Invoke(view, new object[] { method, JsonSerializer.SerializeToElement(data) });

            for (int i = 0; i < views.Length; i++)
            {
                int other = (i + 1) % views.Length;
                var card = broker.GetTask(tasks[i]);
                Assert.False(broker.UpdateTaskStatus(card.Id, "done", projects[other].Id, routes[other], card.UpdatedAt).Success);
                var dispatch = new
                {
                    threadId = sessions[i].ThreadId,
                    item = new
                    {
                        id = Guid.NewGuid().ToString("N"), type = "collabAgentToolCall", tool = "spawnAgent",
                        senderThreadId = sessions[i].ThreadId, receiverThreadIds = new[] { helpers[i] }, status = "completed",
                        prompt = $"MultiTerminal assignment: {card.Id} {card.UpdatedAt:O}\nVerify {projects[i].Name} fixture."
                    }
                };
                Notify(views[i], "item/completed", dispatch);
                Notify(views[other], "item/completed", dispatch);
                var notice = broker.SendMessage(broker.GetTerminal(routes[i]).Id, routes[other], $"fixture:{i}").GetAwaiter().GetResult();
                Assert.True(notice.Success);
            }

            for (int i = 0; i < views.Length; i++)
            {
                int other = (i + 1) % views.Length;
                int sender = (i + views.Length - 1) % views.Length;
                Assert.Equal($"fixture:{sender}", Assert.Single(broker.GetMessages(broker.GetTerminal(routes[i]).Id)).Content);
                Assert.Equal(tasks[i], Assert.Single(sessions[i].HelperTaskBindings).TaskId);
                Assert.Equal(routes[i], broker.GetTask(tasks[i]).Assignee);
                Notify(views[i], "turn/started", new { threadId = helpers[i] });
                Notify(views[other], "turn/completed", new { threadId = helpers[i], turn = new { status = "completed" } });
                Assert.False(sessions[other].Helpers.ContainsKey(helpers[i]));
                Notify(views[i], "turn/completed", new { threadId = helpers[i], turn = new { status = "completed" } });
                Assert.Equal("in_progress", broker.GetTask(tasks[i]).Status);

                var usage = new { threadId = sessions[i].ThreadId, tokenUsage = new { fixtureTokens = i + 100 } };
                Notify(views[i], "thread/tokenUsage/updated", usage);
                Notify(views[other], "thread/tokenUsage/updated", usage);
                Assert.Equal(i + 100, Assert.Single(sessions[i].TokenUsage).Value.GetProperty("fixtureTokens").GetInt32());
                Assert.False(sessions[other].TokenUsage.ContainsKey(sessions[i].ThreadId));
            }
            Assert.Equal(originalProfiles, broker.ListProfiles().Profiles.Count);
        }
        finally
        {
            foreach (var view in views) view.Dispose();
        }
    }
}
