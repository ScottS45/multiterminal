using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    internal sealed record MemoryInspectionTurn(string ProjectWorkspace, string Workspace, string Session, string Turn, string Status,
        string Scope = null)
    {
        // Use the native thread's reported CWD only after it matches the workspace of this pane.
        internal static string VerifiedWorkspace(JsonElement thread, string session, string paneWorkspace)
        {
            string expected = DrivePath(paneWorkspace);
            if (!Guid.TryParseExact(session, "D", out _) || ReadString(thread, "id") != session ||
                !string.IsNullOrEmpty(ReadString(thread, "parentThreadId")) ||
                ReadString(thread, "threadSource") is "subagent" or "guardian_review" || expected == null)
                return null;
            string reported = DrivePath(ReadString(thread, "cwd"));
            return string.Equals(reported, expected, StringComparison.OrdinalIgnoreCase) ? reported : null;
        }

        internal static (string Id, string Status) LatestTurn(JsonElement page, string activeTurn)
        {
            var rows = Field(page, "data");
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() != 1) return default;
            string turn = ReadString(rows[0], "id");
            return Guid.TryParseExact(turn, "D", out _) && (activeTurn == null || turn == activeTurn)
                ? (turn, ReadString(rows[0], "status")) : default;
        }

        internal static string DrivePath(string path)
        {
            if (path?.StartsWith(@"\\?\", StringComparison.Ordinal) == true) path = path[4..];
            if (string.IsNullOrEmpty(path) || path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
                !Path.IsPathFullyQualified(path) || path.AsSpan(2).Contains(':')) return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException or IOException) { return null; }
        }

        internal bool MatchesEvidence(JsonElement result)
        {
            JsonElement inspection = Field(result, "turn_inspection");
            string scope = ReadString(result, "project");
            return !string.IsNullOrWhiteSpace(scope) && (Scope == null || scope == Scope) &&
                ReadString(inspection, "session") == Session && ReadString(inspection, "turn") == Turn;
        }

        internal static JsonElement Field(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;

        internal static string ReadString(JsonElement value, string name) =>
            Field(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
    }

    public sealed partial class ConversationDocument
    {
        private static string MemoryToolsRoot => MultiTerminal.Services.CodexEdition.CompanionToolsRoot;
        private const int MemoryOutputBytes = 48 * 1024;
        private bool _memoryInspectionBusy;
        private MemoryInspectionTurn _inspectedTurn;
        private string _antigravityLearningState;
        private Task<AntigravityLocalSkill> _antigravitySkill;

        private void StartLocalAntigravitySkillLookup(string query)
        {
            if (!string.IsNullOrWhiteSpace(query) && _antigravitySkill == null)
                _antigravitySkill = AntigravityCompletionEvidence.FindLocalSkillAsync(MemoryProjectWorkspace(), _session.WorkingDirectory,
                    query, includeMemory: true);
        }

        // The WebView can choose a detail category. Scope and native evidence IDs always come from the host.
        private async Task InspectMemoryAsync(JsonElement request)
        {
            var id = MemoryInspectionTurn.Field(request, "id");
            if (id.ValueKind != JsonValueKind.Number || !id.TryGetInt32(out int requestId) || requestId <= 0) return;
            string detail = String(request, "detail", "summary");
            if (detail is not ("summary" or "checkpoint" or "delivery" or "knowledge" or "skills")) return;

            void Status(string message) => Post("memoryInspection", new { id = requestId, detail, message });
            if (_memoryInspectionBusy) { Status("An inspection is already running. Try again in a moment."); return; }
            if (_session.Provider == AntigravityProvider)
            {
                string query = (_broker.GetTask(_session.TaskId)?.Title ?? _session.Title)?.Trim();
                if (string.IsNullOrEmpty(query) || query == "New conversation")
                {
                    Status("Start a task or name this conversation to look up reviewed local skills.");
                    return;
                }
                _memoryInspectionBusy = true;
                try
                {
                    StartLocalAntigravitySkillLookup(query);
                    var skill = await _antigravitySkill;
                    Post("memoryInspection", new { id = requestId, detail, localSkill = skill, learning = _antigravityLearningState });
                }
                finally { _memoryInspectionBusy = false; _antigravitySkill = null; }
                return;
            }
            if (_session.Provider != "codex" || !Guid.TryParseExact(_session.ThreadId, "D", out _))
            {
                Status("A native Codex turn is required to inspect memory and skills.");
                return;
            }

            bool summary = detail == "summary";
            if (summary) _inspectedTurn = null;
            string session = _session.ThreadId;
            string projectWorkspace = MemoryProjectWorkspace();
            if (projectWorkspace == null || MemoryInspectionTurn.DrivePath(_session.WorkingDirectory) == null)
            {
                Status("This pane has no verified local project workspace.");
                return;
            }

            _memoryInspectionBusy = true;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                MemoryInspectionTurn binding = summary
                    ? await ReadMemoryTurnAsync(projectWorkspace, session, deadline.Token) : _inspectedTurn;
                if (binding == null)
                {
                    Status(summary ? "A matching native workspace and turn could not be verified."
                        : "Refresh the turn summary before opening its evidence.");
                    return;
                }
                if (!CurrentMemoryBinding(binding)) { Status("The pane identity changed. Refresh the inspection."); return; }
                var result = await ReadMemoryEvidenceAsync(binding, detail, deadline.Token);
                if (_disposing) return;
                if (!CurrentMemoryBinding(binding)) { Status("The pane identity changed. Refresh the inspection."); return; }
                if (!binding.MatchesEvidence(result))
                {
                    Status("Scoped evidence is unavailable for this turn.");
                    return;
                }
                if (summary) _inspectedTurn = binding with { Scope = MemoryInspectionTurn.ReadString(result, "project") };
                Post("memoryInspection", new { id = requestId, detail, result, turnStatus = binding.Status,
                    workspace = binding.Workspace, checkedAt = DateTimeOffset.Now });
            }
            catch (OperationCanceledException) { Status("The local inspection timed out or was interrupted."); }
            catch (Exception error) when (error is IOException or InvalidOperationException or
                System.ComponentModel.Win32Exception or JsonException)
            {
                // Paths, stdout and tracebacks can contain private source evidence.
                Trace.TraceWarning("Memory inspection unavailable: {0}", error.GetType().Name);
                Status("The local memory service could not be read.");
            }
            finally { _memoryInspectionBusy = false; }
        }

        private string MemoryProjectWorkspace()
        {
            if (_session.ProjectId != _project.Id) return null;
            var registered = _projectDatabase == null ? _project : _projectDatabase.GetRichProject(_project.Id);
            return MemoryInspectionTurn.DrivePath(registered?.Path);
        }

        private bool CurrentMemoryBinding(MemoryInspectionTurn binding) =>
            _session.Provider == "codex" && _session.ThreadId == binding.Session &&
            string.Equals(MemoryProjectWorkspace(), binding.ProjectWorkspace, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(MemoryInspectionTurn.DrivePath(_session.WorkingDirectory), binding.Workspace, StringComparison.OrdinalIgnoreCase);

        private async Task<MemoryInspectionTurn> ReadMemoryTurnAsync(string projectWorkspace, string session, CancellationToken token)
        {
            // The read-only history client can inspect restored panes without resuming the thread or acquiring task ownership.
            using var history = _threadReady && _codex != null ? null : new CodexConversationClient();
            if (history != null)
                await history.StartHistoryAsync(SettingsService.Default.GetCodexBinaryPath()).WaitAsync(token);
            var client = history ?? _codex;
            var native = await client.RequestAsync("thread/read", new { threadId = session, includeTurns = false }).WaitAsync(token);
            var thread = MemoryInspectionTurn.Field(native, "thread");
            string workspace = MemoryInspectionTurn.VerifiedWorkspace(thread, session, _session.WorkingDirectory);
            if (workspace == null) return null;
            var page = await client.RequestAsync("thread/turns/list", new
            {
                threadId = session, itemsView = "notLoaded", sortDirection = "desc", limit = 1
            }).WaitAsync(token);
            var (turn, status) = MemoryInspectionTurn.LatestTurn(page, _turnId);
            return turn == null ? null : new(projectWorkspace, workspace, session, turn, status);
        }

        // Run the existing local reader with argument boundaries and reject excess output before parsing it.
        private static async Task<JsonElement> ReadMemoryEvidenceAsync(MemoryInspectionTurn binding, string detail, CancellationToken token)
        {
            string reader = Path.Combine(MemoryToolsRoot, "integrations", "automatic-skills", "memory_context.py");
            var start = new ProcessStartInfo(Path.Combine(MemoryToolsRoot, "environments", "analysis", "Scripts", "python.exe"))
            {
                CreateNoWindow = true, UseShellExecute = false, WorkingDirectory = MemoryToolsRoot,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in new[] { "-B", "-X", "utf8", reader, "inspect-turn", "--project-workspace", binding.ProjectWorkspace,
                "--workspace", binding.Workspace, "--session-id", binding.Session, "--turn-id", binding.Turn,
                "--max-chars", detail == "summary" ? "3600" : "7200" })
                start.ArgumentList.Add(argument);
            // The reader rechecks the scope captured by the summary before serving a focused read.
            if (binding.Scope != null)
            {
                start.ArgumentList.Add("--project");
                start.ArgumentList.Add(binding.Scope);
            }
            start.ArgumentList.Add(detail == "summary" ? "--index-health" : "--detail");
            if (detail != "summary") start.ArgumentList.Add(detail);

            using var process = Process.Start(start) ?? throw new IOException("The memory reader did not start.");
            try
            {
                var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                byte[] output = new byte[MemoryOutputBytes + 1];
                int length = await process.StandardOutput.BaseStream.ReadAtLeastAsync(output, output.Length, false, token);
                if (length > MemoryOutputBytes) throw new IOException("The memory reader exceeded its response limit.");
                await Task.WhenAll(process.WaitForExitAsync(token), stderr);
                if (process.ExitCode != 0) return default;
                using var document = JsonDocument.Parse(output.AsMemory(0, length));
                return document.RootElement.Clone();
            }
            finally
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch (InvalidOperationException) { }
            }
        }
    }
}
