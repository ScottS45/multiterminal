using MultiTerminal.MCPServer.Models;
using MultiTerminal.Services;
using RegisteredProject = MultiTerminal.Models.Project;

namespace MultiTerminal.Tests;

public sealed class ProjectReleaseMetadataTests
{
    [Fact]
    public async Task RegisteredProjectKeepsEachVersionAndChangelogEntryWithoutPortableConfig()
    {
        string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
        string state = Directory.CreateTempSubdirectory("mt-release-").FullName;
        Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
        try
        {
            using var database = new ProjectDatabase();
            using var projects = new ProjectService(database);
            var project = RegisteredProject.Create("Website fixture", Path.Combine(state, "Website"));
            project.SourcePath = Path.Combine(state, "Website source");
            project.CurrentVersion = "1.2.3";
            project.ChangeLog = "Original entry";
            project.TeamLead = "Hephaestus";
            database.SaveRichProject(project);

            using var secondDatabase = new ProjectDatabase();
            using var secondProjects = new ProjectService(secondDatabase);
            var versioning = new VersioningService(projects);
            var one = new ChangelogService(versioning);
            var two = new ChangelogService(new VersioningService(secondProjects));
            var first = new KanbanTask { ProjectId = project.Id, Title = "fix: First completed task" };
            var second = new KanbanTask { ProjectId = project.Id, Title = "fix: Second completed task" };

            await Task.WhenAll(Task.Run(() => one.AddChangelogEntry(first)), Task.Run(() => two.AddChangelogEntry(second)));

            var updated = database.GetRichProject(project.Id);
            Assert.Equal("1.2.5", updated.CurrentVersion);
            Assert.Equal("Hephaestus", updated.TeamLead);
            Assert.Contains("## v1.2.4", updated.ChangeLog);
            Assert.Contains("## v1.2.5", updated.ChangeLog);
            Assert.Contains("First completed task", updated.ChangeLog);
            Assert.Contains("Second completed task", updated.ChangeLog);
            Assert.Contains("Original entry", updated.ChangeLog);
            Assert.Equal("1.2.5", versioning.GetCurrentVersion(project.SourcePath));

            Assert.Throws<InvalidOperationException>(() => versioning.BumpRegisteredVersion(project.Id,
                VersioningService.BumpType.Patch, _ => throw new InvalidOperationException("Fixture failure")));
            Assert.Equal("1.2.5", database.GetRichProject(project.Id).CurrentVersion);
            Assert.Equal(updated.ChangeLog, database.GetRichProject(project.Id).ChangeLog);
            Assert.Equal("1.3.0", versioning.BumpVersion(project.Path, VersioningService.BumpType.Minor));
            Assert.Equal(updated.ChangeLog, database.GetRichProject(project.Id).ChangeLog);
            Assert.False(File.Exists(Path.Combine(project.Path, ".claude", "project.json")));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", previous);
        }
    }
}
