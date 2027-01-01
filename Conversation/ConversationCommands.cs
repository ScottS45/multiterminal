using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    internal enum ConversationCommandKind { Status, ViewGoal, StartGoal, EditGoal, PauseGoal, ResumeGoal, ClearGoal }

    internal sealed record ConversationCommand(ConversationCommandKind Kind, string Objective = null)
    {
        internal static ConversationCommand Parse(string text)
        {
            var parts = text.Trim().Split((char[])null, 3, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;
            if (parts[0].Equals("/status", StringComparison.OrdinalIgnoreCase))
                return parts.Length == 1 ? new(ConversationCommandKind.Status) :
                    throw new InvalidOperationException("Use /status without arguments.");
            if (!parts[0].Equals("/goal", StringComparison.OrdinalIgnoreCase)) return null;
            if (parts.Length == 1) return new(ConversationCommandKind.ViewGoal);
            var action = parts[1].ToLowerInvariant() switch
            {
                "view" or "status" => ConversationCommandKind.ViewGoal,
                "edit" => ConversationCommandKind.EditGoal,
                "pause" => ConversationCommandKind.PauseGoal,
                "resume" => ConversationCommandKind.ResumeGoal,
                "clear" => ConversationCommandKind.ClearGoal,
                _ => ConversationCommandKind.StartGoal
            };
            if (action == ConversationCommandKind.StartGoal)
                return new(action, ValidateObjective(text.Trim()[parts[0].Length..].Trim()));
            if (action == ConversationCommandKind.EditGoal)
                return new(action, parts.Length == 3 ? ValidateObjective(parts[2].Trim()) : null);
            if (parts.Length != 2) throw new InvalidOperationException($"Use /goal {parts[1]} without arguments.");
            return new(action);
        }

        internal static string ParseNativeDraft(string text)
        {
            text = text.Trim();
            if (text.Equals("/commands", StringComparison.OrdinalIgnoreCase)) return "/";
            if (text.Length > 4000 || text.Length < 2 || text[0] != '/') return null;
            if (text.AsSpan().IndexOfAnyInRange('\0', '\u001f') >= 0 || text.Contains('\u007f')) return null;
            int split = text.IndexOf(' ');
            var command = split < 0 ? text[1..] : text[1..split];
            foreach (char letter in command)
                if (!char.IsAsciiLetterOrDigit(letter) && letter != '-' && letter != '_') return null;
            return command.Length > 0 ? text : null;
        }

        private static string ValidateObjective(string objective) => objective.Length is > 0 and <= 4000 ? objective :
            throw new InvalidOperationException("Use a goal objective between 1 and 4,000 characters.");
    }

    internal sealed record ConversationGoal(string Objective, string Status, long TokensUsed, long? TokenBudget, long ElapsedSeconds)
    {
        internal long? CreatedAt { get; init; }

        internal static ConversationGoal Read(JsonElement payload, string threadId)
        {
            if (!payload.TryGetProperty("goal", out var goal) || goal.ValueKind == JsonValueKind.Null) return null;
            if (goal.GetProperty("threadId").GetString() != threadId)
                throw new InvalidOperationException("Codex returned a goal for a different thread.");
            return new(goal.GetProperty("objective").GetString(), goal.GetProperty("status").GetString(),
                goal.GetProperty("tokensUsed").GetInt64(),
                goal.TryGetProperty("tokenBudget", out var budget) && budget.ValueKind == JsonValueKind.Number ? budget.GetInt64() : null,
                goal.GetProperty("timeUsedSeconds").GetInt64())
            {
                CreatedAt = goal.TryGetProperty("createdAt", out var created) && created.ValueKind == JsonValueKind.Number
                    ? created.GetInt64() : null
            };
        }

        internal static async Task<ConversationGoal> ClearCompletedAsync(Func<string, object, Task<JsonElement>> request,
            string threadId, ConversationGoal expected, Func<bool> stillCurrent)
        {
            if (expected?.Status != "complete") return expected;

            // Native clear has no goal-ID precondition. Re-read before mutating and use
            // notifications from the owning connection to detect intervening changes.
            var latest = Read(await request("thread/goal/get", new { threadId }), threadId);
            if (latest?.Status != "complete" || latest.CreatedAt != expected.CreatedAt ||
                latest.Objective != expected.Objective || !stillCurrent())
                return latest;

            var cleared = await request("thread/goal/clear", new { threadId, origin = "automatic" });
            return cleared.GetProperty("cleared").GetBoolean()
                ? null : Read(await request("thread/goal/get", new { threadId }), threadId);
        }

        internal object ToView() => new { objective = Objective, status = Status, tokensUsed = TokensUsed,
            tokenBudget = TokenBudget, elapsedSeconds = ElapsedSeconds };
    }

    public sealed partial class ConversationDocument
    {
        private ConversationGoal _conversationGoal;
        private bool _goalCommandRunning;
        private int _goalNotificationVersion;
        private Task _goalAutoClear = Task.CompletedTask;

        private static async Task<ConversationGoal> ReadConversationGoalAsync(CodexConversationClient client, string threadId)
        {
            var result = await client.RequestAsync("thread/goal/get", new { threadId });
            return ConversationGoal.Read(result, threadId);
        }

        private void UpdateConversationGoal(ConversationGoal goal)
        {
            // A native goal can continue after a turn ends. Settle the board only when it exits that state.
            if (_conversationGoal?.Status == "active" && goal?.Status != "active" && !_working)
            {
                if (goal?.Status == "complete") _finishedTurnSucceeded ??= true;
                else _finishedTurnSucceeded = false;
            }
            _conversationGoal = goal;
            Post("conversationGoal", goal?.ToView());
            SettleFinishedTurnTasks();
            ScheduleCompletedGoalClear();
        }

        private void ScheduleCompletedGoalClear()
        {
            if (_disposing || !_threadReady || _working || _goalCommandRunning || !_goalAutoClear.IsCompleted ||
                _ownership == null || _codex == null || _conversationGoal?.Status != "complete")
                return;

            _goalAutoClear = AutoClearCompletedGoalAsync(_codex, _conversationGoal);
        }

        private async Task AutoClearCompletedGoalAsync(CodexConversationClient client, ConversationGoal expected)
        {
            try { await ClearCompletedGoalAsync(client, expected); }
            catch (Exception error) when (IsGoalCommandError(error))
            {
                // Keep the completed goal available for a retry through the next /goal command.
                System.Diagnostics.Debug.WriteLine("Could not automatically clear the completed Codex goal: " + error.Message);
            }
        }

        private async Task<ConversationGoal> ClearCompletedGoalAsync(CodexConversationClient client, ConversationGoal expected)
        {
            string threadId = _session.ThreadId;
            int version = _goalNotificationVersion;
            bool StillCurrent() => !_disposing && _session.ThreadId == threadId && version == _goalNotificationVersion;
            var latest = await ConversationGoal.ClearCompletedAsync(client.RequestAsync, threadId, expected, StillCurrent);
            if (StillCurrent()) UpdateConversationGoal(latest);
            return _conversationGoal;
        }

        private static bool IsGoalCommandError(Exception error) =>
            error is InvalidOperationException or IOException or TimeoutException or OperationCanceledException or
                JsonException or KeyNotFoundException or System.ComponentModel.Win32Exception or System.Net.WebSockets.WebSocketException;

        private async Task HandleConversationCommandAsync(JsonElement request)
        {
            string text = String(request, "text", "");
            try
            {
                var command = ConversationCommand.Parse(text);
                if (command == null)
                {
                    var draft = ConversationCommand.ParseNativeDraft(text) ?? throw new InvalidOperationException("This command is unavailable.");
                    await OpenNativeCommandsAsync(request, text, draft);
                    return;
                }
                if (command.Kind == ConversationCommandKind.Status)
                {
                    var task = string.IsNullOrEmpty(_session.TaskId) ? null : _broker.GetTask(_session.TaskId);
                    Post("conversationCommandResult", new { text, title = "Conversation status", summary = _status,
                        project = _project.Name, workingDirectory = _session.WorkingDirectory, threadId = _session.ThreadId,
                        provider = _session.Provider, model = _session.Model, effort = _session.Effort,
                        taskId = task?.Id, taskStatus = task?.Status, showUsage = _session.Provider == "codex" });
                    return;
                }
                if (_session.Provider != "codex" || String(request, "provider", _session.Provider) != "codex")
                    throw new InvalidOperationException("Goals are available in Codex conversations.");
                if (_goalCommandRunning || (_working && !_threadReady))
                    throw new InvalidOperationException("Wait for Codex to connect or finish the current goal command.");

                bool heldOwnership = _ownership != null;
                _goalCommandRunning = true;
                try
                {
                    await _goalAutoClear;
                    await RunGoalCommandAsync(command, request, text);
                }
                finally
                {
                    _goalCommandRunning = false;
                    if (!heldOwnership && _codex == null) ReleaseOwnership();
                    SettleFinishedTurnTasks();
                    ScheduleCompletedGoalClear();
                }
            }
            catch (Exception error) when (IsGoalCommandError(error))
            {
                Post("conversationCommandResult", new { text, title = "Command failed", summary = error.Message, error = true });
            }
        }

        private async Task RunGoalCommandAsync(ConversationCommand command, JsonElement request, string text)
        {
            // Reading an inactive thread never loads it as a writer or starts its saved Goal.
            using var history = _threadReady || string.IsNullOrEmpty(_session.ThreadId) ? null : new CodexConversationClient();
            if (history != null) await history.StartHistoryAsync(SettingsService.Default.GetCodexBinaryPath());
            var client = _threadReady ? _codex : history;
            int version = _goalNotificationVersion;
            var current = client == null ? null : await ReadConversationGoalAsync(client, _session.ThreadId);
            if (version == _goalNotificationVersion) UpdateConversationGoal(current);
            else current = _conversationGoal;

            if (current?.Status == "complete" && command.Kind != ConversationCommandKind.ClearGoal)
            {
                EnsureOwnership();
                current = await ClearCompletedGoalAsync(client, current);
            }

            if (command.Kind == ConversationCommandKind.ViewGoal)
            {
                Post("conversationCommandResult", new { text, title = "Goal", summary = current == null ? "No goal set." : "Current goal shown below.",
                    showGoal = current != null });
                return;
            }
            if (command.Kind == ConversationCommandKind.StartGoal && current != null)
                throw new InvalidOperationException("A goal already exists. Use /goal edit to revise it or /goal clear before starting a new one.");
            if (command.Kind != ConversationCommandKind.StartGoal && current == null)
                throw new InvalidOperationException("Set a goal first using /goal followed by your objective.");
            if (command.Kind == ConversationCommandKind.EditGoal && command.Objective == null)
            {
                Post("conversationCommandResult", new { text, title = "Edit goal", summary = "Edit the objective in the composer, then send it.",
                    draft = "/goal edit " + current.Objective });
                return;
            }
            if (command.Kind == ConversationCommandKind.ResumeGoal && current.Status == "complete")
                throw new InvalidOperationException("This goal is complete. Clear it before starting a new one.");

            bool startsWork = command.Kind is ConversationCommandKind.StartGoal or ConversationCommandKind.ResumeGoal ||
                command.Kind == ConversationCommandKind.EditGoal && current.Status == "active";
            EnsureOwnership();
            if (startsWork)
            {
                _stopRequested = false;
                _userRequestedCompaction = false;
                if (string.IsNullOrEmpty(_session.ThreadId)) ApplyConversationSelection(request);
                RegisterIdentity();
                EnsureAssignedTaskReady(preparing: true, startingGoal: true);
                await EnsureCodexThreadReadyAsync();
                if (!_threadReady || _stopRequested) throw new InvalidOperationException("Goal work was stopped before it could start.");
                EnsureAssignedTaskReady(startingGoal: true);
                SaveIfDirty();
                client = _codex;
            }

            version = _goalNotificationVersion;
            var fields = new Dictionary<string, object> { ["threadId"] = _session.ThreadId, ["origin"] = "user" };
            if (command.Objective != null) fields["objective"] = command.Objective;
            if (command.Kind is ConversationCommandKind.StartGoal or ConversationCommandKind.ResumeGoal) fields["status"] = "active";
            if (command.Kind == ConversationCommandKind.PauseGoal) fields["status"] = "paused";
            if (command.Kind == ConversationCommandKind.ClearGoal)
            {
                var cleared = await client.RequestAsync("thread/goal/clear", fields);
                if (!cleared.GetProperty("cleared").GetBoolean()) throw new InvalidOperationException("The goal was already cleared.");
                if (version == _goalNotificationVersion) UpdateConversationGoal(null);
            }
            else
            {
                var saved = await client.RequestAsync("thread/goal/set", fields);
                if (version == _goalNotificationVersion) UpdateConversationGoal(ConversationGoal.Read(saved, _session.ThreadId));
            }
            Post("conversationCommandResult", new { text, title = "Goal", summary = command.Kind == ConversationCommandKind.ClearGoal
                ? "Goal cleared." : "Goal updated.", threadReady = _threadReady });
        }
    }
}
