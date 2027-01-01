// Local adaptation of MultiTerminal. Original MIT license remains in LICENSE.
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using MultiTerminal.API;

namespace MultiTerminal.Services
{
    /// <summary>Separates this Codex edition from the upstream installation and project files.</summary>
    public static class CodexEdition
    {
        public static bool Enabled => true;
        public static string StateRoot
        {
            get
            {
                var configured = Environment.GetEnvironmentVariable("MULTITERMINAL_CODEX_STATE");
                if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
                // Preserve existing side-by-side installations without a machine-specific path.
                var adjacent = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "state"));
                return Directory.Exists(adjacent) ? adjacent : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MultiTerminal.Codex", "state");
            }
        }
        // Companion integrations are optional. The fallback keeps lookups inside local application state.
        internal static string CompanionToolsRoot =>
            Environment.GetEnvironmentVariable("MULTITERMINAL_AI_TOOLS_ROOT") is { Length: > 0 } configured
                ? Path.GetFullPath(configured)
                : Path.Combine(StateRoot, "companion-tools");

        public static string RoamingRoot => Path.Combine(StateRoot, "roaming");
        public static string LocalRoot => Path.Combine(StateRoot, "local");

        public static void Initialize()
        {
            if (StateRoot.StartsWith(@"\\", StringComparison.Ordinal))
                throw new InvalidOperationException("Coordination storage must be a local directory.");
            Directory.CreateDirectory(RoamingRoot);
            Directory.CreateDirectory(LocalRoot);
            // Initialize gates before any services cache them. Saved settings default to off.
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(WorktreeConfig.ModeEnvVar)))
                Environment.SetEnvironmentVariable(WorktreeConfig.ModeEnvVar, SettingsService.Default.GetWorktreeMode());
            Environment.SetEnvironmentVariable("MULTITERMINAL_ORACLE", SettingsService.Default.GetOracleEnabled() ? "1" : "0");
            var configuredCodex = SettingsService.Default.GetCodexBinaryPath();
            if (string.IsNullOrWhiteSpace(configuredCodex) || (Path.IsPathRooted(configuredCodex) && !File.Exists(configuredCodex)))
            {
                var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                    .Where(directory => !string.IsNullOrWhiteSpace(directory))
                    .Select(directory => Path.Combine(directory.Trim().Trim('"'), "codex.exe"));
                var localCodex = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "OpenAI", "Codex", "bin", "codex.exe");
                var discovered = File.Exists(localCodex) ? localCodex : candidates.FirstOrDefault(File.Exists);
                if (discovered != null) SettingsService.Default.SetCodexBinaryPath(discovered);
            }
            SettingsService.Default.SetCodexDefaultAgentName("Codex");
            using var projects = new ProjectService();
            SeedProjects(projects);
        }

        private static void SeedProjects(ProjectService service)
        {
            var manifestPath = Path.Combine(StateRoot, "projects.json");
            if (!File.Exists(manifestPath)) return;
            using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
            foreach (var profile in document.RootElement.EnumerateObject())
            {
                string root = profile.Value.GetProperty("root").GetString();
                if (!Directory.Exists(root)) continue;
                var existing = service.GetAllRegisteredProjects().FirstOrDefault(p => string.Equals(p.Path, root, StringComparison.OrdinalIgnoreCase));
                if (existing != null) continue;
                var project = service.RegisterProject(root, profile.Name,
                    "Local Codex coordination. Read-only research by default; preserve project preflight and single-writer rules.");
                project.DefaultTerminal = Models.TerminalKindHelper.CodexValue;
                project.GitAutoCommit = false;
                service.SaveProject(project);
            }
        }

        /// <summary>Runs an isolated REST host for protocol verification without opening a terminal or calling a model.</summary>
        public static bool TryRunCommand()
        {
            var arguments = Environment.GetCommandLineArgs();
            int importIndex = Array.IndexOf(arguments, "--import-team-profiles");
            bool updatePreferences = arguments.Contains("--update-team-profile-preferences");
            if (updatePreferences) importIndex = Array.IndexOf(arguments, "--update-team-profile-preferences");
            if (importIndex >= 0)
            {
                if (importIndex + 1 >= arguments.Length)
                {
                    Environment.ExitCode = 1;
                    return true;
                }
                string manifest = Path.GetFullPath(arguments[importIndex + 1]);
                try
                {
                    TeamProfileImportService.Import(manifest, updatePreferences);
                }
                catch (Exception error)
                {
                    File.WriteAllText(manifest + ".error.json", JsonSerializer.Serialize(new { error = error.Message }));
                    Environment.ExitCode = 1;
                }
                return true;
            }

            if (Environment.GetCommandLineArgs().Contains("--codex-prepare"))
            {
                Initialize();
                CodexPromptService.EnsureStartupFiles();
                using var registry = new ProjectService();
                var profiles = registry.GetAllRegisteredProjects().Select(entry =>
                {
                    var project = new Models.Project { Id = entry.Id, Name = entry.Name, Path = entry.Path, SourcePath = entry.Path };
                    var launch = LaunchCommandBuilder.BuildCodexCommand(project);
                    if (launch.BootstrapError != null) throw new InvalidOperationException(launch.BootstrapError);
                    return new { project.Name, launch.WorkingDirectory, launch.AutoRunCommand };
                }).ToList();
                File.WriteAllText(Path.Combine(StateRoot, "launch-profiles.json"), JsonSerializer.Serialize(profiles));
                return true;
            }
            if (!Environment.GetCommandLineArgs().Contains("--codex-smoke-host")) return false;
            Initialize();
            string ready = Path.Combine(StateRoot, "smoke-host.ready");
            string stop = Path.Combine(StateRoot, "smoke-host.stop");
            using var projects = new ProjectService();
            using var server = new MultiTerminalRestServer(5050, projects);
            try
            {
                server.StartAsync().GetAwaiter().GetResult();
                File.WriteAllText(ready, DateTime.UtcNow.ToString("O"));
                var deadline = DateTime.UtcNow.AddMinutes(3);
                while (!File.Exists(stop) && DateTime.UtcNow < deadline) System.Threading.Thread.Sleep(100);
            }
            catch (Exception error)
            {
                File.WriteAllText(Path.Combine(StateRoot, "smoke-host.error"), error.ToString());
                Environment.ExitCode = 1;
            }
            finally
            {
                if (File.Exists(ready)) File.Delete(ready);
            }
            return true;
        }
    }
}
