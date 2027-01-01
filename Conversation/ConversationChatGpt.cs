using System;
using System.Linq;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Models;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2213", Justification = "RunChatGptTurnAsync owns and disposes the token source after cancellation.")]
        private CancellationTokenSource _chatGptTurn;
        private readonly ChatGptAuth _chatGptAuth = new();
        private ChatGptResponsesClient _chatGptClient;
        private static readonly object CommandSchema = new
        {
            type = "function", name = "run_project_command",
            description = "Run one command in the real project working directory under the configured Windows sandbox. Use shell powershell, cmd, or dotnet. Returns exit code and output.",
            parameters = new
            {
                type = "object", properties = new { shell = new { type = "string" }, script = new { type = "string" } },
                required = new[] { "shell", "script" }, additionalProperties = false
            }
        };

        private async Task ConnectChatGptAsync(JsonElement request)
        {
            if (IsWorking) throw new InvalidOperationException("Wait for the current turn to finish before connecting.");
            ApplyConversationSelection(request);
            if (_session.Provider != TerminalKindHelper.ChatGptValue) return;
            EnsureOwnership();
            _working = true;
            SetStatus("Connecting to ChatGPT…");
            try
            {
                await EnsureChatGptAsync();
                _working = false;
                SetStatus("Ready · ChatGPT");
            }
            catch { _working = false; SetStatus("ChatGPT connection failed"); throw; }
        }

        private async Task EnsureChatGptAsync()
        {
            using var cancellation = new CancellationTokenSource();
            _chatGptTurn = cancellation;
            try
            {
                if (!_chatGptAuth.IsSignedIn) await _chatGptAuth.SignInAsync(cancellation.Token);
                var models = await _chatGptAuth.GetModelsAsync(cancellation.Token);
                if (models.Count == 0) throw new InvalidOperationException("No ChatGPT models are available for this account.");
                if (!models.Any(model => model.Slug == _session.Model)) _session.Model = models[0].Slug;
                _chatGptClient ??= new ChatGptResponsesClient(_chatGptAuth);
                _dirty = true;
                SaveIfDirty();
                Post("chatgptCatalog", new { models = models.Select(model => new { id = model.Slug, displayName = model.Name }), model = _session.Model, applied = true });
            }
            finally { _chatGptTurn = null; }
        }

        private async Task<string> RunChatGptTurnAsync()
        {
            string id = "chatgpt-" + Guid.NewGuid().ToString("N");
            var messages = _session.Messages.Select(message => new { role = message.Role, content = ChatGptMessageText(message) }).ToArray();
            string instructions = $"You are ChatGPT assisting the user in MultiTerminal on project {_project.Name}. " +
                $"The working directory is {_session.WorkingDirectory}. Use the available project tools to inspect source, " +
                "make authorized changes and run checks. Read applicable project instructions before changing files. " +
                "Tool availability may change between turns, so follow the tools currently supplied even if earlier messages described different access. " +
                "Respect the user's task and all configured project folder rules. Report tool failures and verification accurately." +
                ProjectFolderAccess.Instructions(ReadFolderAccess());
            if (!string.IsNullOrEmpty(_session.LinkedTaskId) && _broker.GetTask(_session.LinkedTaskId) is { } task)
            {
                string checklist = string.Join("\n", task.GetChecklist().Select(item => $"- [{item.Status}] {item.Item}"));
                instructions += $"\n\nCurrent task card: {task.Title}\n{task.Description}\n\nChecklist:\n{checklist}" +
                    $"\n\nRecorded work: {task.ImplementationSummary}\n\nRecorded verification: {task.TestResults}\n\nContinuation notes: {task.ContinuationNotes}";
            }
            using var cancellation = new CancellationTokenSource();
            _chatGptTurn = cancellation;
            SetStatus("Working · ChatGPT");
            try
            {
                await _chatGptClient.StreamWithToolsAsync(_session.Model, messages, instructions,
                    ChatGptProjectFiles.Schemas.Append(CommandSchema).ToArray(), ExecuteChatGptToolAsync, delta =>
                    OnUi(() => HandleNotification("item/agentMessage/delta", JsonSerializer.SerializeToElement(new { itemId = id, delta }))), cancellation.Token);
                HandleNotification("turn/completed", JsonSerializer.SerializeToElement(new { turn = new { id, status = "completed" } }));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                HandleNotification("turn/completed", JsonSerializer.SerializeToElement(new { turn = new { id, status = "stopped" } }));
            }
            finally { _chatGptTurn = null; }
            return id;
        }

        private async Task<string> ExecuteChatGptToolAsync(string name, string arguments, CancellationToken cancellationToken)
        {
            using var input = JsonDocument.Parse(arguments);
            SetStatus("ChatGPT · " + name.Replace('_', ' '));
            if (name == "run_project_command")
            {
                string shell = input.RootElement.GetProperty("shell").GetString();
                string script = input.RootElement.GetProperty("script").GetString();
                var result = await ChatGptCommandRunner.RunAsync(_session.WorkingDirectory, shell, script,
                    ReadFolderAccess(), cancellationToken);
                return JsonSerializer.Serialize(result);
            }
            return await ChatGptProjectFiles.ExecuteAsync(name, input.RootElement,
                MemoryProjectWorkspace() ?? _session.WorkingDirectory, _session.WorkingDirectory,
                ReadFolderAccess(), cancellationToken);
        }

        private string ChatGptMessageText(ConversationMessage message)
        {
            var result = new StringBuilder(message.Text);
            foreach (var attachment in message.Attachments)
            {
                if (!_store.OwnsAttachment(attachment)) throw new InvalidOperationException("A saved attachment is unavailable: " + attachment.Name);
                var info = new FileInfo(attachment.Path);
                if (info.Length > 1024 * 1024) throw new InvalidOperationException("ChatGPT text attachments must be 1 MB or smaller: " + attachment.Name);
                string text = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(attachment.Path));
                if (text.IndexOf('\0') >= 0) throw new InvalidOperationException("ChatGPT attachments must be text files: " + attachment.Name);
                result.Append("\n\nAttached file ").Append(attachment.Name).Append(":\n").Append(text);
            }
            return result.ToString();
        }

        private void OpenLinkedRuntime(string provider)
        {
            if (provider is not ("codex" or "chatgpt" or "local")) throw new InvalidOperationException("Choose Codex, ChatGPT or Local AI.");
            string taskId = _session.TaskId ?? _session.LinkedTaskId;
            if (string.IsNullOrEmpty(taskId)) throw new InvalidOperationException("Link this conversation to a task before opening its other conversation.");
            var existing = _store.ListMetadata(ProjectId, int.MaxValue)
                .FirstOrDefault(item => item.Provider == provider && (item.TaskId == taskId || item.LinkedTaskId == taskId));
            if (existing != null)
            {
                HistoryRequested?.Invoke(existing.Id);
                return;
            }
            if (provider == "codex") throw new InvalidOperationException("No Codex conversation is linked to this task yet.");
            var task = _broker.GetTask(taskId);
            if (task == null || task.ProjectId != ProjectId) throw new InvalidOperationException("The linked task is unavailable.");
            var session = new ConversationSession
            {
                ProjectId = ProjectId, ProjectName = _project.Name, WorkingDirectory = _session.WorkingDirectory,
                Provider = provider, LinkedTaskId = taskId, Title = (provider == "local" ? "Qwen4 review - " : "ChatGPT · ") + task.Title, HasCustomTitle = true
            };
            _store.Save(session);
            NewConversationRequested?.Invoke(session);
        }

        private void StopChatGpt() => _chatGptTurn?.Cancel();
    }
}
