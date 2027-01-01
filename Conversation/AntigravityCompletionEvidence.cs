using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    internal sealed record AntigravityLocalSkill(string Status, string Name = null, string Path = null,
        string Project = null, string Revision = null, string Sha256 = null, JsonElement? LocalContext = null);

    internal static class AntigravityCompletionEvidence
    {
        private static string ToolsRoot => MultiTerminal.Services.CodexEdition.CompanionToolsRoot;
        private const string Retain = "from importlib import import_module; raise SystemExit(import_module('automatic-skills.lifecycle').managed_completion_main())";
        private const string Lookup = "from importlib import import_module; raise SystemExit(import_module('automatic-skills.lifecycle').managed_skill_lookup_main())";

        // Called after the managed ACP turn and conditional Task Board settlement agree on this assignment.
        internal static async Task<string> RecordAsync(string projectWorkspace, string workingDirectory,
            string projectId, string taskId, string childAssignee, string providerSessionId, string providerTurnId,
            DateTime taskRevisionUtc)
        {
            projectWorkspace = MemoryInspectionTurn.DrivePath(projectWorkspace);
            workingDirectory = MemoryInspectionTurn.DrivePath(workingDirectory);
            if (projectWorkspace == null || workingDirectory == null || taskRevisionUtc == default)
                return "skipped";

            var result = await RunLocalAsync(Retain, new
            {
                projectWorkspace, workingDirectory, projectId, taskId, childAssignee, providerSessionId, providerTurnId,
                taskRevisionUtc = (taskRevisionUtc.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(taskRevisionUtc, DateTimeKind.Utc)
                    : taskRevisionUtc.ToUniversalTime()).ToString("O", CultureInfo.InvariantCulture)
            });
            string status = MemoryInspectionTurn.ReadString(result, "status");
            return status is "draft" or "already-retained" or "skipped" ? status : "unavailable";
        }

        // Supply a checked pointer for the local operator's view. The hosted prompt does not use this path.
        internal static async Task<AntigravityLocalSkill> FindLocalSkillAsync(string projectWorkspace,
            string workingDirectory, string query, bool includeMemory = false)
        {
            projectWorkspace = MemoryInspectionTurn.DrivePath(projectWorkspace);
            workingDirectory = MemoryInspectionTurn.DrivePath(workingDirectory);
            if (projectWorkspace == null || workingDirectory == null || string.IsNullOrWhiteSpace(query) || query.Length > 1000)
                return new("skipped");

            var result = await RunLocalAsync(Lookup, new { projectWorkspace, workingDirectory, query, includeMemory });
            string status = MemoryInspectionTurn.ReadString(result, "status");
            JsonElement context = MemoryInspectionTurn.Field(result, "context");
            JsonElement? localContext = context.ValueKind == JsonValueKind.Object ? context : null;
            if (status != "match")
                return new(status is "no-match" or "skipped" ? status : "unavailable",
                    Project: MemoryInspectionTurn.ReadString(result, "project"), LocalContext: localContext);

            string Read(string name) => MemoryInspectionTurn.ReadString(result, name);
            return new("match", Read("name"), Read("path"), Read("project"), Read("revision"), Read("sha256"), localContext);
        }

        private static async Task<JsonElement> RunLocalAsync(string entry, object request)
        {
            // The console venv launcher can attach its child to a console even with CreateNoWindow.
            string python = Path.Combine(ToolsRoot, "environments", "analysis", "Scripts", "pythonw.exe");
            if (!File.Exists(python)) return default;
            var start = new ProcessStartInfo(python)
            {
                WorkingDirectory = Path.Combine(ToolsRoot, "integrations"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string argument in new[] { "-E", "-s", "-B", "-X", "utf8", "-c", entry })
                start.ArgumentList.Add(argument);
            string payload = JsonSerializer.Serialize(request);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            try
            {
                using var process = Process.Start(start) ?? throw new IOException("Local learning reader did not start.");
                try
                {
                    var token = timeout.Token;
                    var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                    var response = new byte[4097];
                    var output = process.StandardOutput.BaseStream.ReadAtLeastAsync(response, response.Length, false, token);
                    await process.StandardInput.WriteAsync(payload.AsMemory(), token);
                    process.StandardInput.Close();
                    int length = await output;
                    if (length >= response.Length) return default;
                    await Task.WhenAll(process.WaitForExitAsync(token), stderr);
                    if (process.ExitCode != 0) return default;
                    using var result = JsonDocument.Parse(response.AsMemory(0, length));
                    return result.RootElement.Clone();
                }
                finally
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or
                InvalidOperationException or UnauthorizedAccessException or OperationCanceledException or JsonException)
            {
                Trace.TraceWarning("Local Antigravity learning unavailable: {0}", error.GetType().Name);
                return default;
            }
        }
    }
}
