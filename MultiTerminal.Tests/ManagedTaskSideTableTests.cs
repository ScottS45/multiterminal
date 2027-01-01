using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;

namespace MultiTerminal.Tests;

public sealed class ManagedTaskSideTableTests
{
    [Fact]
    public async Task ManagedWritesFollowCurrentAssignmentAndNativeWritesRemainAvailable()
    {
        string state = Path.Combine(Path.GetTempPath(), "mt-managed-side-" + Guid.NewGuid().ToString("N"));
        string priorState = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
        string priorMode = Environment.GetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
                Environment.SetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE", "off");
                Directory.CreateDirectory(state);
                using var broker = new MessageBroker();
                var project = Project.Create("fixture", state);
                var created = broker.CreateTask("fixture", "fixture", "user", "todo", "normal", project.Id);
                Assert.True(created.Success);
                string task = created.TaskId;
                Assert.True(broker.ClaimTask(task, "owner", expectedProjectId: project.Id).Success);
                var reports = new TaskReportsController(broker);
                var files = new TasksController(broker);
                SaveReportRequest Report(string actor, string scope) => new() { AgentName = "owner", ReportContent = "content", UpdatedBy = actor, ManagedProjectId = scope };
                LinkFileRequest Link(string actor, string scope, string path) => new() { FilePath = path, UpdatedBy = actor, ManagedProjectId = scope };
                Assert.IsType<ObjectResult>(reports.SaveReport(task, Report("other", project.Id)));
                Assert.IsType<ObjectResult>(reports.SaveReport(task, Report("owner", "wrong-project")));
                Assert.Empty(broker.GetTaskReports(task));
                Assert.IsType<OkObjectResult>(reports.SaveReport(task, Report("owner", project.Id)));
                Assert.IsType<OkObjectResult>(files.LinkFile(task, Link("owner", project.Id, "a.cs")));
                Assert.IsType<ObjectResult>(files.UnlinkFile(task, new() { FilePath = "a.cs", UpdatedBy = "other", ManagedProjectId = project.Id }));
                Assert.Single(broker.GetTaskFiles(task).Files);
                // Hold the actual task lock while reassignment commits, so the queued old-owner
                // report must observe the new assignment when it acquires that same lock.
                var service = typeof(MessageBroker).GetField("_taskService", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic).GetValue(broker);
                var getLock = service.GetType().GetMethod("TaskWriteLock", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                object taskLock = getLock.Invoke(service, new object[] { task });
                using var entered = new ManualResetEventSlim();
                Task<IActionResult> queuedReport;
                lock (taskLock)
                {
                    queuedReport = Task.Run(() => { entered.Set(); return reports.SaveReport(task, Report("owner", project.Id)); });
                    Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
                    Assert.True(broker.ClaimTask(task, "new-owner", allowReassign: true, expectedProjectId: project.Id).Success);
                }
                Assert.IsType<ObjectResult>(queuedReport.GetAwaiter().GetResult());
                Assert.IsType<ObjectResult>(files.LinkFile(task, Link("owner", project.Id, "b.cs")));
                Assert.IsType<ObjectResult>(files.UnlinkFile(task, new() { FilePath = "a.cs", UpdatedBy = "owner", ManagedProjectId = project.Id }));
                Assert.Single(broker.GetTaskReports(task));
                Assert.Single(broker.GetTaskFiles(task).Files);
                Assert.IsType<OkObjectResult>(reports.SaveReport(task, Report(null, null)));
                Assert.IsType<OkObjectResult>(files.LinkFile(task, Link(null, null, "native.cs")));
                Assert.IsType<OkResult>(files.UnlinkFile(task, new() { FilePath = "a.cs" }));
                completion.SetResult();
            }
            catch (Exception ex) { completion.SetException(ex); }
            finally
            {
                Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", priorState);
                Environment.SetEnvironmentVariable("MULTITERMINAL_WORKTREE_MODE", priorMode);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(30));
        thread.Join();
    }
}
