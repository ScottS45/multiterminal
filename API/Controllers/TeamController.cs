using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Controllers
{
    [ApiController]
    [Route("api/team")]
    public class TeamController : ControllerBase
    {
        private readonly MessageBroker _broker;
        private readonly ProjectService _projectService;
        private readonly ProjectDatabase _projectDb;

        public TeamController(MessageBroker broker, ProjectService projectService, ProjectDatabase projectDb)
        {
            _broker = broker;
            _projectService = projectService;
            _projectDb = projectDb;
        }

        /// <summary>
        /// GET /api/team/profiles — All team member profiles with online status.
        /// Used by ClaudeRemote to populate the agent picker when launching terminals.
        /// </summary>
        [HttpGet("profiles")]
        public IActionResult GetAllProfiles()
        {
            var activeTerminals = _broker.GetTerminals();
            var onlineNames = new System.Collections.Generic.HashSet<string>(
                activeTerminals
                    .Where(t => t.IsConnected)
                    .Select(t => t.Name),
                System.StringComparer.OrdinalIgnoreCase);

            var profiles = (_broker.ListProfiles().Profiles ?? []).Select(profile =>
            {
                return new
                {
                    profileId = profile.Id,
                    name = profile.DisplayName ?? profile.Id,
                    role = profile.Role ?? "",
                    runtimeProvider = AiModelService.GetRuntimeProvider(profile),
                    preferredModel = profile.PreferredModel,
                    preferredReasoningEffort = profile.PreferredReasoningEffort,
                    isOnline = onlineNames.Contains(profile.Id) || onlineNames.Contains(profile.DisplayName ?? profile.Id),
                    isTeamLead = profile.IsTeamLead
                };
            }).ToList();

            return Ok(new { count = profiles.Count, profiles });
        }

        /// <summary>
        /// Get configured team members and discover profiles eligible for managed delegation.
        /// </summary>
        [HttpGet("roster")]
        public IActionResult GetTeamRoster([FromQuery] string projectPath = null, [FromQuery] string projectId = null)
        {
            if (string.IsNullOrWhiteSpace(projectPath) && string.IsNullOrWhiteSpace(projectId))
                return Problem(detail: "projectId or projectPath is required", statusCode: 400);

            // SQLite owns current projects. Legacy portable projects can still show their configured team.
            var registered = !string.IsNullOrWhiteSpace(projectId) ? _projectDb.GetRichProject(projectId) :
                _projectService.FindRegisteredProjectByPath(projectPath);
            var project = registered ?? (string.IsNullOrWhiteSpace(projectId) ? _projectService.LoadProject(projectPath) : null);
            if (project == null)
                return Problem(detail: "No project matched the supplied ID or path.", statusCode: 404);

            var roster = new List<object>();
            foreach (var agentName in project.TeamAgents ?? [])
            {
                var profileResult = _broker.GetProfile(agentName);
                if (profileResult.Success && profileResult.Profile != null)
                {
                    var profile = profileResult.Profile;
                    roster.Add(new
                    {
                        name = agentName,
                        profileId = profile.Id,
                        runtimeProvider = AiModelService.GetRuntimeProvider(profile),
                        hasProfile = true,
                        preferredModel = profile.PreferredModel ?? "sonnet",
                        agentInstructions = profile.AgentInstructions,
                        role = profile.Role,
                        skills = profile.GetSkills(),
                        isOnline = profile.IsOnline,
                        isTeamLead = profile.IsTeamLead
                    });
                }
                else
                {
                    roster.Add(new
                    {
                        name = agentName,
                        profileId = (string)null,
                        runtimeProvider = (string)null,
                        hasProfile = false,
                        preferredModel = "sonnet",
                        agentInstructions = (string)null,
                        role = (string)null,
                        skills = new List<string>(),
                        isOnline = false,
                        isTeamLead = false
                    });
                }
            }

            var availableSpecialists = registered == null ? [] : (_broker.ListProfiles().Profiles ?? [])
                .Where(profile => !ManagedDelegationPolicy.IsLocalProfile(profile.Id))
                .Concat(ManagedDelegationPolicy.LocalAvailable(string.IsNullOrWhiteSpace(registered.SourcePath) ? registered.Path : registered.SourcePath)
                    ? ManagedDelegationPolicy.LocalProfiles() : [])
                .Where(profile => ManagedDelegationPolicy.ProfileAvailableInProject(profile, registered.Id))
                .Select(profile => new
                {
                    profileId = profile.Id, name = profile.DisplayName ?? profile.Id, role = profile.Role,
                    runtimeProvider = AiModelService.GetRuntimeProvider(profile), model = profile.PreferredModel,
                    reasoningEffort = profile.PreferredReasoningEffort
                })
                .Where(profile => profile.runtimeProvider is "antigravity" or "codex" or "local")
                .OrderBy(profile => profile.name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return Ok(new
            {
                projectId = registered?.Id,
                projectName = project.Name,
                projectPath = project.Path,
                teamLead = project.TeamLead,
                agents = roster,
                availableSpecialists
            });
        }

    }
}
