using MultiTerminal.Conversation;
using MultiTerminal.Models;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public sealed class ProductionFoldersTests
{
    [Fact]
    public void ProductionFoldersRoundTripWithoutChangingOtherProjectsOrPathTypes()
    {
        string fixture = Directory.CreateTempSubdirectory("mt-production-folders-").FullName;
        string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_TEST_DB");
        Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", Path.Combine(fixture, "test.db"));

        try
        {
            using var database = new ProjectDatabase();
            var website = Project.Create("Website", Path.Combine(fixture, "website"));
            var other = Project.Create("Other project", Path.Combine(fixture, "other"));
            database.SaveRichProject(website);
            database.SaveRichProject(other);
            string live = Path.Combine(fixture, "Live Website");
            string assets = Path.Combine(fixture, "Live Assets");
            database.SaveProjectPath(new ProjectPath { ProjectId = website.Id, PathType = "docs", PathValue = "docs" });
            database.SaveProductionFolders(other.Id, [live]);

            database.SaveProductionFolders(website.Id, [live + Path.DirectorySeparatorChar, assets, live]);
            Assert.Equal(new[] { assets, live }, database.GetProductionFolders(website.Id));
            Assert.Throws<ArgumentException>(() => database.SaveProductionFolders(website.Id, ["relative"]));
            Assert.Equal(new[] { assets, live }, database.GetProductionFolders(website.Id));

            database.SaveProductionFolders(website.Id, []);
            Assert.Empty(database.GetProductionFolders(website.Id));
            Assert.Equal("docs", Assert.Single(database.GetProjectPaths(website.Id)).PathType);
            Assert.Equal(live, Assert.Single(database.GetProductionFolders(other.Id)));
        }
        finally
        {
            Environment.SetEnvironmentVariable("MULTITERMINAL_TEST_DB", previous);
        }
    }

    [Fact]
    public void ChatInstructionsRecognizeTheUsersIntentAndRetainNativePermissions()
    {
        Assert.Empty(ConversationDocument.ProductionFolderInstructions([]));
        const string folder = @"D:\Live Site";
        string instructions = ConversationDocument.ProductionFolderInstructions([folder]);
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(folder), instructions);
        Assert.Contains("read-only", instructions);
        Assert.Contains("their request in context", instructions);
        Assert.Contains("Do not require the word implement", instructions);
        Assert.Contains("existing Codex and operating-system permission flow", instructions);
    }
}
