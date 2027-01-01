using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Services;
using WeifenLuo.WinFormsUI.Docking;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        internal string ExternalProjectName => _project.Name;
        internal Uri CodexDesktopChatLink => _session.Provider == "codex" && Guid.TryParse(_session.ThreadId, out var threadId)
            ? new Uri($"codex://threads/{threadId:D}") : null;
        internal bool HasExternalHelper(string id) => _helpers.ContainsKey(id) || HasWorkspaceWorker(id);
        internal bool CanAcceptExternalMessage => !_disposing && !IsWorking &&
            _session.Provider == "codex" && !string.IsNullOrWhiteSpace(_session.ThreadId);

        internal bool BlocksConversation(ConversationDocument requested) =>
            !ReferenceEquals(this, requested) && !IsDisposed && !_disposing && (_ownership != null || _threadReady) &&
            SharesOwnership(_session, requested._session);

        internal static bool SharesOwnership(ConversationSession owner, ConversationSession requested)
        {
            bool Same(string left, string right) =>
                !string.IsNullOrWhiteSpace(left) && string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
            return Same(owner.Id, requested.Id) ||
                (Same(owner.Provider, requested.Provider) && Same(owner.ThreadId, requested.ThreadId)) ||
                (Same(owner.ProjectId, requested.ProjectId) && Same(owner.TaskId, requested.TaskId));
        }

        internal bool CanCloseWithoutInterrupting => !IsDisposed && !_disposing && !IsWorking &&
            !HasPendingWorkspaceWorker && _connecting == null;

        internal bool CloseIdleBlocker()
        {
            if (!CanCloseWithoutInterrupting) return false;
            // Wait for this pane's idle app-server to exit so it can release its native writer.
            if (_codex != null && !_codex.TerminateOwnedProcess()) return false;
            Close();
            return IsDisposed || DockPanel == null;
        }

        internal OpenConversationPane ExternalPaneInfo(IDockContent active) => new(
            ConversationId, Text, _session.Provider, _session.ThreadId, _session.ProfileId,
            ReferenceEquals(this, active) || (active != null && _monitors.Values.Any(monitor => ReferenceEquals(monitor, active))),
            _helpers.Select(pair => new OpenConversationAgent(pair.Key, String(pair.Value, "name", "Helper"),
                String(pair.Value, "status", "unknown"))).Concat(WorkspaceSessions().Select(session =>
                    new OpenConversationAgent(session.Id, _broker.GetProfile(session.ProfileId)?.Profile?.DisplayName ?? session.ProfileId,
                        WorkspaceWorkerStatus(session)))).ToArray());

        internal async Task<ExternalConversationResult> SubmitExternalMessageAsync(string text, CancellationToken deadline,
            API.Controllers.DesktopCodexController.Command desktopCommand = null)
        {
            try
            {
                var request = JsonSerializer.SerializeToElement(new
                {
                    text, profileId = _session.ProfileId, provider = _session.Provider, model = _session.Model, effort = _session.Effort,
                });
                // The regular Send path holds native-thread ownership and rechecks project and task scope before the turn.
                string turnId = await SendAsync(request, external: true, deadline, desktopCommand);
                return string.IsNullOrEmpty(turnId)
                    ? new("not-submitted", 409, Error: "The conversation stopped before starting the turn.")
                    : new("submitted", 200, TurnId: turnId);
            }
            catch (DesktopModelSelectionException error)
            {
                return new("not-submitted", 400, Error: error.Message);
            }
            catch (Exception)
            {
                // A dropped app-server reply can leave an accepted turn without a local acknowledgment.
                return new("unconfirmed", 503, Error: "Codex did not confirm submission. Check the original conversation before retrying.");
            }
        }
    }
}
