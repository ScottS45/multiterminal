using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.API.Controllers;
using MultiTerminal.Conversation;
using MultiTerminal.Models;
using MultiTerminal.Services;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal
{
    public partial class MainForm
    {
        private async Task<(int Status, object Body)> DispatchDesktopCodexAsync(
            string projectId, DesktopCodexController.Command command, CancellationToken deadline)
        {
            var unavailable = Task.FromResult<(int, object)>((503, new { error = "MultiTerminal is not ready." }));
            var operation = await DispatchProjectControlAsync(() => ApplyDesktopCodexAsync(projectId, command, deadline), unavailable);
            return await operation;
        }

        private async Task<(int Status, object Body)> ApplyDesktopCodexAsync(
            string projectId, DesktopCodexController.Command command, CancellationToken deadline)
        {
            deadline.ThrowIfCancellationRequested();
            var project = _sharedProjectDatabase.GetRichProject(projectId);
            if (project == null) return (404, new { error = "Unknown project." });
            if (command.Action == "models")
            {
                string directory = string.IsNullOrWhiteSpace(project.SourcePath) ? project.Path : project.SourcePath;
                if (!Directory.Exists(directory)) return (409, new { error = "The project working directory is unavailable." });
                try
                {
                    using var client = new CodexConversationClient();
                    await client.StartModelDiscoveryAsync(SettingsService.Default.GetCodexBinaryPath(), Path.GetFullPath(directory))
                        .WaitAsync(deadline);
                    var settings = await client.RequestAsync("config/read", new { cwd = directory, includeLayers = false })
                        .WaitAsync(deadline);
                    string provider = settings.GetProperty("config").TryGetProperty("model_provider", out var value) &&
                        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    return (200, new { models = await client.ListModelsAsync(provider, deadline) });
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    return (503, new { error = "The Codex runtime model catalog is unavailable." });
                }
            }
            var store = new ConversationStore();
            ConversationDocument.DesktopCodexEntry SavedMetadata(ConversationSession session)
            {
                var profile = string.IsNullOrEmpty(session.ProfileId) ? null : _mcpServer.Broker.GetProfile(session.ProfileId)?.Profile;
                return ConversationDocument.DesktopCodexMetadata(session, "saved", profile?.DisplayName,
                    profile?.PreferredModel, profile?.PreferredReasoningEffort);
            }
            if (command.Action == "list")
            {
                var open = OpenProjectPanes(projectId).ToDictionary(pane => pane.ConversationId);
                var saved = store.ListMetadata(projectId, int.MaxValue);
                var recorded = saved.Select(session => session.Id).ToHashSet();
                int offset = int.TryParse(command.Cursor, out int cursor) ? cursor : 0;
                var entries = saved.Where(session => session.Delegation?.AgentWorkspace != true)
                    .Select(session => open.TryGetValue(session.Id, out var live)
                        ? live.DesktopCodexMetadata() : SavedMetadata(session))
                    .Concat(open.Values.Where(pane => !recorded.Contains(pane.ConversationId)).Select(pane => pane.DesktopCodexMetadata()))
                    .Where(item => item.Provider == "codex" && (string.IsNullOrWhiteSpace(command.Agent) ||
                        string.Equals(item.Agent, command.Agent, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(item.RegisteredIdentity, command.Agent, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(item.Profile, command.Agent, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(item.Title, command.Agent, StringComparison.OrdinalIgnoreCase)))
                    .Skip(offset).Take(51).ToArray();
                return (200, new
                {
                    conversations = entries.Take(50).ToArray(),
                    nextCursor = entries.Length > 50 ? (offset + 50).ToString(System.Globalization.CultureInfo.InvariantCulture) : null
                });
            }

            var pane = command.Action == "start" ? null : FindExternalConversation(projectId, command.ConversationId);
            ConversationSession savedSession = null;
            if (pane == null && command.Action != "start")
            {
                try { savedSession = store.Load(command.ConversationId, projectId); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
                { return (404, new { error = "Saved conversation is unavailable in this project." }); }
                if (savedSession.Provider != "codex" || savedSession.Delegation?.AgentWorkspace == true)
                    return (409, new { error = "Select a Codex lead conversation." });
                if (command.Action == "read")
                    return (200, ConversationDocument.DesktopCodexSnapshot(savedSession, SavedMetadata(savedSession), null,
                        TaskStatus(savedSession), command.Cursor));
                if (command.Action != "send") return (409, new { error = "The conversation has no open turn." });
            }

            if (pane == null)
            {
                if (command.Action == "start" && command.Agent != null &&
                    _mcpServer.Broker.GetProfile(command.Agent)?.Success != true)
                    return (400, new { error = "Use an existing MultiTerminal profile ID." });
                // Open through the normal document factory so profile, project, ownership and task rules still apply.
#pragma warning disable CA2000
                pane = CreateConversation(project, TerminalKind.Codex, savedSession?.ProfileId ?? command.Agent, savedSession);
#pragma warning restore CA2000
                if (pane.DesktopCodexMetadata().Provider != "codex")
                {
                    pane.Dispose();
                    return (409, new { error = "The selected profile uses a different runtime." });
                }
                try { pane.Show(_dockPanel, DockState.Document); SaveOpenConversations(); }
                catch { pane.Dispose(); throw; }
            }

            var result = await pane.ApplyDesktopCodexAsync(command, deadline);
            return result;
        }

        private string TaskStatus(ConversationSession session)
        {
            string id = session.TaskId ?? session.LinkedTaskId;
            var task = id == null ? null : _mcpServer.Broker.GetTask(id);
            return task?.ProjectId == session.ProjectId ? task.Status : null;
        }
    }
}
