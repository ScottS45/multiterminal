using System;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.API.Controllers;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        internal sealed record DesktopCodexEntry(string ConversationId, string ThreadId, string Provider,
            string Agent, string Profile, string RegisteredIdentity, string Title, string State, string TaskId, DateTime UpdatedUtc,
            string ConfiguredModel, string ConfiguredReasoningEffort);
        internal sealed class DesktopModelSelectionException(string message) : Exception(message);
        private string _desktopRolloutPath;
        private string _desktopReroutedTurn;
        private string _desktopReroutedModel;
        private Task _desktopSettingsRead;
        private (string Model, string Effort)? _desktopSettingsToRestore;
        private (string Model, string Effort)? _desktopSubmittedSettings;

        private void RecordDesktopTurnCompletion(string turnId, string status)
        {
            _session.DesktopLastTurnId = turnId;
            _session.DesktopLastTurnStatus = status;
            _session.DesktopActualModel = null;
            _session.DesktopActualReasoningEffort = null;
            _session.DesktopSettingsWarning = null;
            string reroutedModel = turnId == _desktopReroutedTurn ? _desktopReroutedModel : null;
            var submitted = _desktopSubmittedSettings;
            _desktopSubmittedSettings = null;
            _desktopSettingsRead = FinishDesktopTurnSettingsAsync(turnId, reroutedModel, submitted);
        }

        private async Task FinishDesktopTurnSettingsAsync(string turnId, string reroutedModel,
            (string Model, string Effort)? submitted)
        {
            var settings = await DesktopCodexTurnSettings.ReadAsync(_desktopRolloutPath, _session.ThreadId, turnId, reroutedModel);
            if (_disposing || turnId != _session.DesktopLastTurnId) return;
            _session.DesktopActualModel = settings.Model;
            _session.DesktopActualReasoningEffort = settings.Effort;
            if (reroutedModel != null || (submitted is { } requested &&
                ((settings.Model != null && settings.Model != requested.Model) ||
                 (settings.Effort != null && settings.Effort != requested.Effort))))
                _session.DesktopSettingsWarning = "The Codex runtime reported different settings for this turn.";
            if (_desktopSettingsToRestore is { } baseline && _codex != null)
            {
                try
                {
                    await _codex.RequestAsync("thread/settings/update", new
                    {
                        threadId = _session.ThreadId, model = baseline.Model, effort = baseline.Effort
                    }).WaitAsync(TimeSpan.FromSeconds(5));
                    _desktopSettingsToRestore = null;
                }
                catch (Exception error) when (error is InvalidOperationException or TimeoutException or OperationCanceledException or System.IO.IOException)
                {
                    // The next managed turn still sends both effective settings explicitly.
                    const string warning = "Codex did not confirm restoration of the conversation settings.";
                    _session.DesktopSettingsWarning = _session.DesktopSettingsWarning == null ? warning : _session.DesktopSettingsWarning + " " + warning;
                    Post("error", new { message = warning });
                }
            }
            if (_disposing) return;
            _dirty = true;
            SaveIfDirty();
        }

        internal static DesktopCodexEntry DesktopCodexMetadata(ConversationSession session, string state, string agent,
            string profileModel = null, string profileEffort = null)
            => new(session.Id, session.ThreadId, session.Provider, agent ?? session.RegisteredIdentity,
                session.ProfileId, session.RegisteredIdentity, session.Title, state, session.TaskId ?? session.LinkedTaskId, session.UpdatedUtc,
                session.Model ?? profileModel, session.Effort ?? profileEffort);

        internal DesktopCodexEntry DesktopCodexMetadata()
        {
            var profile = string.IsNullOrEmpty(_session.ProfileId) ? null : _broker.GetProfile(_session.ProfileId)?.Profile;
            return DesktopCodexMetadata(_session, _status, profile?.DisplayName, profile?.PreferredModel, profile?.PreferredReasoningEffort);
        }

        // Inline text is enough for supervision. Attachment storage paths and private reasoning stay in the original client.
        internal static object DesktopCodexSnapshot(ConversationSession session, DesktopCodexEntry conversation,
            string turnId, string taskStatus, string cursor)
        {
            int end = int.TryParse(cursor, out int before) ? Math.Min(before, session.Messages.Count) : session.Messages.Count;
            int start = Math.Max(0, end - 24);
            return new
            {
                conversation, turnId, taskStatus,
                lastTurnId = session.DesktopLastTurnId, lastTurnStatus = session.DesktopLastTurnStatus,
                conversation.ConfiguredModel, conversation.ConfiguredReasoningEffort,
                actualModel = session.DesktopActualModel, actualReasoningEffort = session.DesktopActualReasoningEffort,
                settingsWarning = session.DesktopSettingsWarning,
                messages = session.Messages.GetRange(start, end - start).Select(message => new
                {
                    message.Id, message.Role, message.CreatedUtc,
                    text = message.Text?.Length > 8000 ? message.Text[..8000] : message.Text,
                    truncated = message.Text?.Length > 8000
                }).ToArray(),
                nextCursor = start > 0 ? start.ToString(System.Globalization.CultureInfo.InvariantCulture) : null
            };
        }

        private async Task<(string Model, string Effort)> ResolveDesktopTurnSettingsAsync(
            DesktopCodexController.Command command, CancellationToken deadline)
        {
            if (_session.Messages.Count == 0 && string.IsNullOrEmpty(_session.ThreadId) &&
                !string.IsNullOrEmpty(_session.ProfileId) &&
                _broker.GetProfile(_session.ProfileId)?.Profile is { } profile &&
                AiModelService.GetRuntimeProvider(profile) != "codex")
                throw new DesktopModelSelectionException("The selected profile uses a different runtime.");
            await EnsureCodexConnectedAsync().WaitAsync(deadline);
            var configured = DesktopCodexMetadata();
            var result = await _codex.RequestAsync("config/read", new { cwd = _session.WorkingDirectory, includeLayers = false })
                .WaitAsync(deadline);
            var config = result.GetProperty("config");
            var catalog = await _codex.ListModelsAsync(String(config, "model_provider"), deadline);
            var settings = SelectDesktopSettings(command, catalog, configured.ConfiguredModel,
                configured.ConfiguredReasoningEffort, String(config, "model"), String(config, "model_reasoning_effort"));

            // New conversations adopt their first selection. An existing pane keeps its baseline for later turns.
            (_session.Model, _session.Effort) = command.Action == "start" ? settings.Turn : settings.Baseline;
            return settings.Turn;
        }

        internal static ((string Model, string Effort) Baseline, (string Model, string Effort) Turn) SelectDesktopSettings(
            DesktopCodexController.Command command, CodexConversationClient.RuntimeModel[] catalog,
            string configuredModel, string configuredEffort, string runtimeModel, string runtimeEffort)
        {
            string baselineModel = configuredModel ?? runtimeModel ?? catalog.FirstOrDefault(model => model.Available && model.IsDefault)?.Id;
            var baseline = catalog.FirstOrDefault(model => model.Available && model.Id == baselineModel);
            string baselineEffort = configuredEffort ?? runtimeEffort ?? baseline?.DefaultReasoningEffort;
            string modelId = command.Model ?? baselineModel;
            var selected = catalog.FirstOrDefault(model => model.Available && model.Id == modelId);
            if (selected == null)
                throw new DesktopModelSelectionException("The selected model is unavailable in this Codex runtime. Use codex_models to discover available models.");
            string effort = command.ReasoningEffort ?? baselineEffort ?? selected.DefaultReasoningEffort;
            if (!selected.SupportedReasoningEfforts.Contains(effort))
                throw new DesktopModelSelectionException("The selected model does not support that reasoning effort. Supply a supported effort explicitly.");
            return ((baselineModel, baselineEffort), (modelId, effort));
        }

        internal async Task<(int Status, object Body)> ApplyDesktopCodexAsync(
            DesktopCodexController.Command command, CancellationToken deadline)
        {
            if (_disposing || _session.Provider != "codex")
                return (409, new { error = "Select a live Codex conversation." });
            if (_desktopSettingsRead != null && command.Action is ("read" or "send" or "start"))
                await _desktopSettingsRead.WaitAsync(deadline);
            if (command.Action == "read")
            {
                string id = _session.TaskId ?? _session.LinkedTaskId;
                var task = id == null ? null : _broker.GetTask(id);
                return (200, DesktopCodexSnapshot(_session, DesktopCodexMetadata(), _turnId,
                    task?.ProjectId == _session.ProjectId ? task.Status : null, command.Cursor));
            }

            deadline.ThrowIfCancellationRequested();
            if (command.Action is "steer" or "cancel")
            {
                if (!CanSteerLead || command.TurnId != _turnId)
                    return (409, new { error = "The expected lead turn is no longer active." });
                if (command.Action == "cancel")
                {
                    await StopAsync();
                    return (202, new { result = "interrupt-requested", command.TurnId });
                }
                var accepted = await SteerLeadAsync(JsonSerializer.SerializeToElement(new { text = command.Text }));
                return accepted ? (200, new { result = "steered", command.TurnId })
                    : (503, new { error = "Codex did not confirm steering. Read the conversation before retrying." });
            }

            if (IsWorking || _stopRequested && _turnId != null)
                return (409, new { error = "A turn is active. To redirect it, read the current turn ID and steer." });
            if (CompactionEligibility.TryParseContextCommand(command.Text.Trim(), out _))
                return (400, new { error = "Use context commands within Codex." });
            var sent = await SubmitExternalMessageAsync(command.Text, deadline, command);
            return (sent.Status, new { sent.Result, sent.TurnId, sent.Error, ConversationId, threadId = _session.ThreadId });
        }
    }
}
