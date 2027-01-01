using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using MultiTerminal.MCPServer.Models;

namespace MultiTerminal.Services
{
    public static class TeamProfileImportService
    {
        public static void Import(string path, bool updatePreferences = false)
        {
            var profiles = JsonSerializer.Deserialize<List<TeamMemberProfile>>(File.ReadAllText(path));
            if (profiles == null || profiles.Count == 0 || profiles.Any(profile => string.IsNullOrWhiteSpace(profile.Id)))
                throw new InvalidOperationException("The profile manifest must contain named profiles.");
            if (profiles.Select(profile => profile.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != profiles.Count)
                throw new InvalidOperationException("Duplicate profile IDs in manifest.");

            using var database = new TaskDatabase();
            var existing = database.LoadAllProfiles().ToDictionary(profile => profile.Id, StringComparer.OrdinalIgnoreCase);
            var created = new List<string>();
            var preserved = new List<string>();
            var updated = new List<string>();
            foreach (var profile in profiles)
            {
                if (existing.TryGetValue(profile.Id, out var current))
                {
                    if (updatePreferences)
                    {
                        var changed = current.Clone();
                        changed.SkillsJson = profile.SkillsJson;
                        changed.InterestsJson = profile.InterestsJson;
                        if (!string.IsNullOrWhiteSpace(profile.RuntimeProvider))
                        {
                            changed.RuntimeProvider = AiModelService.GetRuntimeProvider(profile);
                            changed.PreferredModel = profile.PreferredModel;
                        }
                        changed.PreferredReasoningEffort = AiModelService.ProfileEffort(changed, profile.PreferredReasoningEffort);
                        database.SaveProfile(changed);
                        updated.Add(profile.Id);
                    }
                    else preserved.Add(profile.Id);
                    continue;
                }

                profile.IsOnline = false;
                database.SaveProfile(profile);
                created.Add(profile.Id);
            }

            var saved = database.LoadAllProfiles();
            if (created.Any(id => !saved.Any(profile => profile.Id == id)))
                throw new InvalidOperationException("Profile import verification failed.");
            File.WriteAllText(path + ".receipt.json", JsonSerializer.Serialize(new
            {
                created,
                preserved,
                updated,
                verifiedUtc = DateTime.UtcNow,
                profiles = saved.Where(profile => created.Contains(profile.Id) || updated.Contains(profile.Id)).Select(profile => new
                {
                    profile.Id,
                    profile.Role,
                    profile.RuntimeProvider,
                    profile.PreferredModel,
                    profile.PreferredReasoningEffort,
                    profile.IsTeamLead,
                    projectIds = profile.GetProjectIds()
                })
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
    }
}
