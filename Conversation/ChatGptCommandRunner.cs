using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    internal static class ChatGptCommandRunner
    {
        private const int OutputLimit = 32 * 1024;
        private const int TimeoutMilliseconds = 80000;

        internal static async Task<ProjectShellResult> RunAsync(string workspace, string shell, string script,
            IReadOnlyList<ProjectFolderAccess> folders, CancellationToken cancellationToken)
        {
            if (shell is not ("cmd" or "dotnet" or "powershell") || string.IsNullOrWhiteSpace(script) || script.Length > 10000 ||
                script.Contains('\0') || script.AsSpan().IndexOfAny('\r', '\n') >= 0)
                throw new ArgumentException("Supply a single cmd or PowerShell command or a dotnet argument line of 1–10,000 characters.");
            if (string.IsNullOrWhiteSpace(workspace) || !Path.IsPathFullyQualified(workspace) || !Directory.Exists(workspace))
                throw new ArgumentException("Choose an existing absolute workspace directory.");
            var normalized = ProjectFolderAccess.Normalize(folders ?? Array.Empty<ProjectFolderAccess>());
            cancellationToken.ThrowIfCancellationRequested();
            using var client = new CodexConversationClient();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromMilliseconds(TimeoutMilliseconds + 5000));
            // Closing the dedicated server also terminates its command when the caller stops waiting.
            using var stop = timeout.Token.Register(() => client.TerminateOwnedProcess());
            await client.StartCommandAsync(SettingsService.Default.GetCodexBinaryPath(), workspace, normalized)
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            var config = await client.RequestAsync("config/read", new { cwd = workspace, includeLayers = false })
                .WaitAsync(timeout.Token).ConfigureAwait(false);
            ValidateConfiguration(config, normalized);
            string processId = Guid.NewGuid().ToString("N");
            string[] command = shell == "powershell"
                ? new[] { Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"), "-NoProfile", "-NonInteractive", "-Command", script }
                : new[] { Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/d", "/s", "/c", shell == "cmd" ? script : "dotnet " + script };
            var response = await client.RequestAsync("command/exec", new
            {
                command, cwd = workspace, processId, permissionProfile = ProjectFolderAccess.CodexProfile,
                timeoutMs = TimeoutMilliseconds, outputBytesCap = OutputLimit
            }).WaitAsync(timeout.Token).ConfigureAwait(false);
            return ParseResult(response);
        }

        internal static void ValidateConfiguration(JsonElement settings, IReadOnlyList<ProjectFolderAccess> folders)
        {
            if (!CodexConversationClient.HasWindowsCommandSandbox(settings) ||
                !settings.TryGetProperty("config", out var config) ||
                !config.TryGetProperty("default_permissions", out var defaultProfile) ||
                defaultProfile.ValueKind != JsonValueKind.String || defaultProfile.GetString() != ProjectFolderAccess.CodexProfile ||
                !config.TryGetProperty("permissions", out var profiles) || profiles.ValueKind != JsonValueKind.Object ||
                !profiles.TryGetProperty(ProjectFolderAccess.CodexProfile, out var profile) || profile.ValueKind != JsonValueKind.Object ||
                !NullOrMissing(profile, "extends") || !NullOrMissing(profile, "workspace_roots") || !NullOrMissing(profile, "credentials") ||
                !profile.TryGetProperty("network", out var network) || network.ValueKind != JsonValueKind.Object ||
                !network.TryGetProperty("enabled", out var enabled) || enabled.ValueKind != JsonValueKind.False ||
                network.EnumerateObject().Any(p => p.Name != "enabled" && p.Value.ValueKind != JsonValueKind.Null) ||
                !profile.TryGetProperty("filesystem", out var filesystem) || filesystem.ValueKind != JsonValueKind.Object ||
                !NullOrMissing(filesystem, "glob_scan_max_depth"))
                throw new InvalidOperationException("Codex did not confirm the required command sandbox profile.");
            var expected = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [":root"] = "read" };
            foreach (var folder in folders) expected.Add(folder.Path, folder.Writable ? "write" : "read");
            var actual = filesystem.EnumerateObject().Where(p => p.Name != "glob_scan_max_depth").ToArray();
            if (actual.Length != expected.Count || actual.Any(p => !expected.TryGetValue(p.Name, out var value) ||
                p.Value.ValueKind != JsonValueKind.String || p.Value.GetString() != value))
                throw new InvalidOperationException("Codex did not confirm the project's exact folder access rules.");
        }

        private static bool NullOrMissing(JsonElement value, string property) =>
            !value.TryGetProperty(property, out var entry) || entry.ValueKind == JsonValueKind.Null;

        internal static ProjectShellResult ParseResult(JsonElement response)
        {
            if (!response.TryGetProperty("exitCode", out var exit) || !exit.TryGetInt32(out int code) ||
                !response.TryGetProperty("stdout", out var stdout) || stdout.ValueKind != JsonValueKind.String ||
                !response.TryGetProperty("stderr", out var stderr) || stderr.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("Codex returned an invalid command result.");
            string output = stdout.GetString(), error = stderr.GetString();
            return new ProjectShellResult(code, output, error,
                Encoding.UTF8.GetByteCount(output) >= OutputLimit || Encoding.UTF8.GetByteCount(error) >= OutputLimit);
        }
    }
}
