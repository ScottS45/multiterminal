using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed class ClaudeConversationClient : IDisposable
    {
        private Process _process;
        private bool _disposed;
        public event Action<string, JsonElement> Notification;
        public event Action<string> SessionIdentified;
        public event Action<string> Failed;

        public static string FindBinary()
        {
            try { return CodexConversationClient.FindExecutable("claude.exe"); }
            catch (FileNotFoundException)
            {
                string native = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm", "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
                if (File.Exists(native)) return native;
                throw new FileNotFoundException("The native Claude Code executable was not found. Install/sign in with Claude Code before choosing it.");
            }
        }

        private void Emit(string method, object value) => Notification?.Invoke(method, JsonSerializer.SerializeToElement(value));
        private static string Text(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String ? item.GetString() : null;

        public async Task<IReadOnlyList<ClaudeResultUsage>> SendAsync(ConversationSession session, string instructions, string text, IReadOnlyList<ConversationAttachment> attachments, IReadOnlyDictionary<string, string> identity)
        {
            if (_process != null && !_process.HasExited) throw new InvalidOperationException("Claude is already responding.");
            string config = Path.Combine(CodexEdition.LocalRoot, "Conversations", "claude-mcp-" + session.Id + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(config));
            File.WriteAllText(config, JsonSerializer.Serialize(new
            {
                mcpServers = new Dictionary<string, object>
                {
                    ["multiterminal"] = new { command = CodexConversationClient.FindExecutable("node.exe"), args = new[] { Path.Combine(CodexEdition.RoamingRoot, "multiterminal", "mcp", "index.js") }, env = identity }
                }
            }));
            var start = new ProcessStartInfo(FindBinary())
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = session.WorkingDirectory,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            foreach (string arg in new[] { "--print", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose", "--include-partial-messages", "--permission-mode", "plan", "--mcp-config", config, "--append-system-prompt", instructions }) start.ArgumentList.Add(arg);
            if (!string.IsNullOrWhiteSpace(session.Model)) { start.ArgumentList.Add("--model"); start.ArgumentList.Add(session.Model); }
            if (!string.IsNullOrWhiteSpace(session.Effort)) { start.ArgumentList.Add("--effort"); start.ArgumentList.Add(session.Effort); }
            if (!string.IsNullOrWhiteSpace(session.ThreadId)) { start.ArgumentList.Add("--resume"); start.ArgumentList.Add(session.ThreadId); }
            foreach (var pair in identity) start.Environment[pair.Key] = pair.Value;
            _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Claude Code.");
            var content = new List<object>();
            foreach (var attachment in attachments)
            {
                if (attachment.IsInlineImage)
                    content.Add(new { type = "image", source = new { type = "base64", media_type = attachment.Mime, data = Convert.ToBase64String(File.ReadAllBytes(attachment.Path)) } });
                else content.Add(new { type = "text", text = attachment.LocalFileReference() });
            }
            if (!string.IsNullOrWhiteSpace(text)) content.Add(new { type = "text", text });
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { type = "user", message = new { role = "user", content } }));
            _process.StandardInput.Close();
            return await ReadTurnAsync(_process, session);
        }

        internal async Task<IReadOnlyList<ClaudeResultUsage>> ReadTurnAsync(Process process, ConversationSession session)
        {
            var errors = process.StandardError.ReadToEndAsync();
            string currentMessage = "claude-" + Guid.NewGuid().ToString("N");
            var resultUsage = new List<ClaudeResultUsage>();
            bool sawAnswer = false;
            bool sawResult = false;
            try
            {
                string line;
                while ((line = await process.StandardOutput.ReadLineAsync()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    string type = Text(root, "type");
                    string nativeSessionId = Text(root, "session_id");
                    if (!string.IsNullOrEmpty(nativeSessionId)) SessionIdentified?.Invoke(nativeSessionId);
                    if (type == "stream_event" && root.TryGetProperty("event", out var stream))
                    {
                        string eventType = Text(stream, "type");
                        if (eventType == "message_start" && stream.TryGetProperty("message", out var message))
                        {
                            currentMessage = Text(message, "id") ?? currentMessage;
                            Emit("item/started", new { item = new { id = currentMessage, type = "agentMessage" } });
                        }
                        if (eventType == "content_block_delta" && stream.TryGetProperty("delta", out var delta) && Text(delta, "type") == "text_delta")
                        {
                            sawAnswer = true;
                            Emit("item/agentMessage/delta", new { itemId = currentMessage, delta = Text(delta, "text") ?? "" });
                        }
                    }
                    else if (type == "assistant" && root.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var blocks))
                    {
                        string messageId = Text(message, "id") ?? currentMessage;
                        string answer = string.Concat(blocks.EnumerateArray().Where(block => Text(block, "type") == "text").Select(block => Text(block, "text")));
                        if (answer.Length > 0)
                        {
                            sawAnswer = true;
                            Emit("item/completed", new { item = new { id = messageId, type = "agentMessage", text = answer } });
                        }
                        foreach (var tool in blocks.EnumerateArray().Where(block => Text(block, "type") == "tool_use"))
                            Emit("item/started", new { item = new { id = Text(tool, "id"), type = "mcpToolCall", tool = Text(tool, "name"), status = "inProgress" } });
                    }
                    else if (type == "result")
                    {
                        sawResult = true;
                        resultUsage.Add(ClaudeResultUsage.FromResult(root, session, currentMessage));
                        bool failed = root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
                        if (failed) throw new InvalidOperationException(Text(root, "result") ?? "Claude could not complete this turn.");
                        if (!sawAnswer && Text(root, "result") is string resultText)
                            Emit("item/completed", new { item = new { id = currentMessage, type = "agentMessage", text = resultText } });
                    }
                }
                await process.WaitForExitAsync();
                string errorText = await errors;
                if (!_disposed && (process.ExitCode != 0 || !sawResult))
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(errorText) ? "Claude exited before completing this turn." : errorText.Substring(0, Math.Min(1800, errorText.Length)));
                if (!_disposed) Emit("turn/completed", new { turn = new { id = currentMessage, status = "completed" } });
            }
            catch (Exception error) when (error is IOException || error is JsonException || error is InvalidOperationException)
            {
                if (!_disposed) Failed?.Invoke(error.Message);
            }
            return resultUsage;
        }

        public void Dispose()
        {
            _disposed = true;
            try { if (_process != null && !_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException || error is System.ComponentModel.Win32Exception) { }
            _process?.Dispose();
        }
    }
}
