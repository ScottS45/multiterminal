using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.API.Controllers;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Models;
using MultiTerminal.Services;

namespace MultiTerminal.Tests;

public sealed class TeamRosterTests
{
    [Fact]
    public void RegisteredProjectWithoutPortableConfigListsEligibleManagedProfiles()
    {
        string previous = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
        string state = Directory.CreateTempSubdirectory("mt-roster-").FullName;
        Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", state);
        try
        {
            using var broker = new MessageBroker();
            using var database = new ProjectDatabase();
            var project = Project.Create("Website", Path.Combine(state, "Website"));
            project.SourcePath = Path.Combine(state, "Website source");
            project.TeamLead = "Hephaestus";
            database.SaveRichProject(project);

            Assert.True(broker.CreateProfile("Hermes", "Hermes", null, "Verification", null, null, null,
                preferredModel: "gemini-4-hydrogen", preferredReasoningEffort: "low", runtimeProvider: "antigravity").Success);
            Assert.True(broker.CreateProfile("OtherProjectGemini", "Other project", null, "Verification", null, null, null,
                projectIds: ["another-project"], preferredModel: "gemini-4-hydrogen", runtimeProvider: "antigravity").Success);
            Assert.True(broker.CreateProfile("DirectClaude", "Direct Claude", null, "Review", null, null, null,
                preferredModel: "sonnet", runtimeProvider: "claude-code").Success);

            using var service = new ProjectService(database);
            var controller = new TeamController(broker, service, database);
            var picker = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(controller.GetAllProfiles()).Value);
            var models = picker.GetProperty("profiles").EnumerateArray().ToDictionary(item => item.GetProperty("profileId").GetString());
            Assert.Equal("antigravity", models["Hermes"].GetProperty("runtimeProvider").GetString());
            Assert.Equal("low", models["Hermes"].GetProperty("preferredReasoningEffort").GetString());
            Assert.Equal("Direct Claude", models["DirectClaude"].GetProperty("name").GetString());
            Assert.Equal("claude-code", models["DirectClaude"].GetProperty("runtimeProvider").GetString());
            foreach (var action in new[] { controller.GetTeamRoster(projectId: project.Id),
                         controller.GetTeamRoster(projectPath: project.Path),
                         controller.GetTeamRoster(projectPath: project.SourcePath.Replace('\\', '/') + "/") })
            {
                var result = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(action).Value);
                Assert.Equal(project.Id, result.GetProperty("projectId").GetString());
                Assert.Equal("Hephaestus", result.GetProperty("teamLead").GetString());
                Assert.Empty(result.GetProperty("agents").EnumerateArray());
                var specialist = Assert.Single(result.GetProperty("availableSpecialists").EnumerateArray());
                Assert.Equal("Hermes", specialist.GetProperty("profileId").GetString());
                Assert.Equal("antigravity", specialist.GetProperty("runtimeProvider").GetString());
                Assert.Equal("gemini-4-hydrogen", specialist.GetProperty("model").GetString());
                Assert.Equal("low", specialist.GetProperty("reasoningEffort").GetString());
            }
            project.SourcePath = @"C:\Sample\AI Tools";
            database.SaveRichProject(project);
            var local = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(controller.GetTeamRoster(projectId: project.Id)).Value);
            var reviewer = Assert.Single(local.GetProperty("availableSpecialists").EnumerateArray(),
                item => item.GetProperty("profileId").GetString() == "local-qwen4");
            Assert.Equal("local", reviewer.GetProperty("runtimeProvider").GetString());
            var reasoning = Assert.Single(local.GetProperty("availableSpecialists").EnumerateArray(),
                item => item.GetProperty("profileId").GetString() == "local-qwen27");
            Assert.Equal("local", reasoning.GetProperty("runtimeProvider").GetString());
            Assert.Equal("reasoning", reasoning.GetProperty("model").GetString());
            var specialists = local.GetProperty("availableSpecialists").EnumerateArray()
                .ToDictionary(item => item.GetProperty("profileId").GetString());
            Assert.Equal("auto", specialists["auto-local"].GetProperty("model").GetString());
            foreach (string id in new[] { "q4-tandem-think", "q38-tandem-iq3" })
            {
                Assert.Equal("local", specialists[id].GetProperty("runtimeProvider").GetString());
                Assert.Equal(id, specialists[id].GetProperty("model").GetString());
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("MULTITERMINAL_CODEX_STATE", previous);
        }
    }
}
