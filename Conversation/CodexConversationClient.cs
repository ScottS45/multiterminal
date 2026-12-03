using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed class CodexConversationClient : IDisposable
    {
        private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement>> _pending = new();
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2213:Disposable fields should be disposed", Justification = "In-flight asynchronous writers may still release this managed-only semaphore after process disposal.")]
        private readonly SemaphoreSlim _writeGate = new(1, 1);
        private readonly CancellationTokenSource _lifetime = new();
        private Process _process;
        private ClientWebSocket _socket;
        private TaskCompletionSource<Uri> _localEndpoint;
        private string _nativeToken;
        internal Uri NativeEndpoint { get; private set; }
        internal string NativeToken => _nativeToken;
        private int _requestId;
        private bool _disposed;
        public event Action<string, JsonElement> Notification;
        public event Action<JsonElement, string, JsonElement> ServerRequest;
        public event Action<string> Failed;

        public async Task StartAsync(string binary, string cwd, IReadOnlyDictionary<string, string> identity, string node = null, string adapter = null, IReadOnlyList<CodexAgentRole> roles = null)
        {
            if (_process != null) return;
            node ??= FindExecutable("node.exe");
            adapter ??= Path.Combine(CodexEdition.RoamingRoot, "multiterminal", "mcp", "index.js");
            if (!File.Exists(adapter)) throw new FileNotFoundException("MultiTerminal MCP adapter is missing.", adapter);
            var start = CreateServerStart(binary, cwd);
            void Config(string key, object value) { start.ArgumentList.Add("-c"); start.ArgumentList.Add(key + "=" + JsonSerializer.Serialize(value)); }
            Config("mcp_servers.multiterminal.command", node);
            Config("mcp_servers.multiterminal.args", new[] { adapter });
            Config("mcp_servers.multiterminal.required", true);
            Config("mcp_servers.multiterminal.startup_timeout_sec", 30);
            Config("agents.max_threads", 3);
            if (roles != null)
                foreach (var role in roles)
                {
                    Config("agents." + role.Name + ".description", role.Description);
                    Config("agents." + role.Name + ".config_file", role.ConfigPath);
                }
            foreach (var pair in identity) Config("mcp_servers.multiterminal.env." + pair.Key, pair.Value);
            await StartServerAsync(start, "multiterminal-conversation", supportNativeMenu: true);
        }

        private static ProcessStartInfo CreateServerStart(string binary, string cwd) => new(string.IsNullOrWhiteSpace(binary) ? "codex.exe" : binary)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = cwd
        };

        internal static async Task<JsonElement> ReadAccountLimitsAsync(string binary)
        {
            // An account read uses the signed-in client without registering, opening or resuming a thread.
            using var client = new CodexConversationClient();
            await client.StartServerAsync(CreateServerStart(binary, CodexEdition.LocalRoot), "multiterminal-usage")
                .WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            return await client.RequestAsync("account/rateLimits/read", new { })
                .WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        }

        // Browsing uses the local App Server without registering an agent or opening a writable thread.
        internal Task StartHistoryAsync(string binary) =>
            StartServerAsync(CreateServerStart(binary, CodexEdition.LocalRoot), "multiterminal-history");

        private async Task StartServerAsync(ProcessStartInfo start, string clientName, bool supportNativeMenu = false)
        {
            start.ArgumentList.Add("app-server");
            if (supportNativeMenu)
            {
                // Codex allocates the port. The server receives only a digest, so its child tools never inherit the token.
                _nativeToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_nativeToken)));
                foreach (string value in new[] { "--listen", "ws://127.0.0.1:0", "--ws-auth", "capability-token", "--ws-token-sha256", digest })
                    start.ArgumentList.Add(value);
                _localEndpoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start Codex.");
            _ = ReadErrorsAsync();
            if (supportNativeMenu)
            {
                _ = DrainStandardOutputAsync();
                NativeEndpoint = await _localEndpoint.Task.WaitAsync(TimeSpan.FromSeconds(15), _lifetime.Token);
                _socket = new ClientWebSocket();
                _socket.Options.Proxy = null;
                _socket.Options.SetRequestHeader("Authorization", "Bearer " + _nativeToken);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                await _socket.ConnectAsync(NativeEndpoint, timeout.Token);
            }
            _ = ReadOutputAsync();
            await RequestAsync("initialize", new { clientInfo = new { name = clientName, version = "1.0" }, capabilities = new { experimentalApi = true } });
            await WriteAsync(new { method = "initialized" });
        }

        private async Task DrainStandardOutputAsync()
        {
            try { await _process.StandardOutput.ReadToEndAsync(_lifetime.Token); }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        public Task<JsonElement> StartThreadAsync(ConversationSession session, string instructions)
        {
            var parameters = new Dictionary<string, object>
            {
                ["cwd"] = session.WorkingDirectory,
                ["approvalPolicy"] = "on-request", ["sandbox"] = "read-only",
                ["developerInstructions"] = instructions
            };
            if (!string.IsNullOrWhiteSpace(session.Model)) parameters["model"] = session.Model;
            if (!string.IsNullOrWhiteSpace(session.Effort)) parameters["config"] = new Dictionary<string, object> { ["model_reasoning_effort"] = session.Effort };
            string method = string.IsNullOrEmpty(session.ThreadId) ? "thread/start" : "thread/resume";
            if (method == "thread/resume") parameters["threadId"] = session.ThreadId;
            return RequestAsync(method, parameters);
        }

        public async Task<JsonElement> RecoverHelperThreadAsync(string id, bool resumeIfNotLoaded = true, string expectedRootId = null)
        {
            var response = await RequestAsync("thread/read", new { threadId = id, includeTurns = false }).WaitAsync(TimeSpan.FromSeconds(5));
            var thread = response.GetProperty("thread");
            ValidateHelperIdentity(thread, id);
            string originalParent = await VerifyHelperAncestryAsync(thread, id, expectedRootId);
            if (resumeIfNotLoaded && thread.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object &&
                status.TryGetProperty("type", out var type) && type.GetString() == "notLoaded")
            {
                response = await RequestAsync("thread/resume", new { threadId = id }).WaitAsync(TimeSpan.FromSeconds(5));
                thread = response.GetProperty("thread");
                ValidateHelperIdentity(thread, id);
                if (expectedRootId != null && (!thread.TryGetProperty("parentThreadId", out var parent) ||
                    parent.ValueKind != JsonValueKind.String || parent.GetString() != originalParent))
                    throw new InvalidOperationException("Native helper parent changed during recovery.");
            }
            return thread;
        }

        internal static void ValidateHelperIdentity(JsonElement thread, string expectedId)
        {
            if (!thread.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != expectedId)
                throw new InvalidOperationException("Native helper identity does not match its saved ID.");
        }

        private async Task<string> VerifyHelperAncestryAsync(JsonElement thread, string id, string rootId)
        {
            if (rootId == null) return null;
            var visited = new HashSet<string>(StringComparer.Ordinal) { id };
            string firstParent = null;
            for (int depth = 0; depth < 16; depth++)
            {
                if (!thread.TryGetProperty("parentThreadId", out var parent) || parent.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(parent.GetString()))
                    throw new InvalidOperationException("Native parent identity is unavailable; the original helper requires handoff.");
                string parentId = parent.GetString();
                firstParent ??= parentId;
                if (parentId == rootId) return firstParent;
                if (!visited.Add(parentId)) throw new InvalidOperationException("Native helper ancestry contains a cycle.");
                var response = await RequestAsync("thread/read", new { threadId = parentId, includeTurns = false }).WaitAsync(TimeSpan.FromSeconds(5));
                thread = response.GetProperty("thread");
                ValidateHelperIdentity(thread, parentId);
            }
            throw new InvalidOperationException("Native helper ancestry exceeded the supported depth.");
        }

        public Task<JsonElement> SendAsync(ConversationSession session, string text, IReadOnlyList<ConversationAttachment> attachments)
        {
            var input = new List<object>();
            if (!string.IsNullOrWhiteSpace(text)) input.Add(new { type = "text", text });
            foreach (var attachment in attachments) input.Add(AttachmentInput(attachment));
            var parameters = new Dictionary<string, object> { ["threadId"] = session.ThreadId, ["input"] = input, ["summary"] = "auto" };
            if (!string.IsNullOrWhiteSpace(session.Model)) parameters["model"] = session.Model;
            if (!string.IsNullOrWhiteSpace(session.Effort)) parameters["effort"] = session.Effort;
            return RequestAsync("turn/start", parameters);
        }

        internal static object AttachmentInput(ConversationAttachment attachment) => attachment.IsInlineImage
            ? new { type = "localImage", path = attachment.Path }
            : new { type = "text", text = attachment.LocalFileReference() };

        public Task<JsonElement> InterruptAsync(string threadId, string turnId) => RequestAsync("turn/interrupt", new { threadId, turnId });
        public bool TerminateOwnedProcess()
        {
            try
            {
                if (_process == null || _process.HasExited) return true;
                _process.Kill(entireProcessTree: true);
                return _process.WaitForExit(2000);
            }
            catch (Exception error) when (error is InvalidOperationException || error is System.ComponentModel.Win32Exception) { return false; }
        }
        public Task RespondAsync(JsonElement id, object result) => WriteAsync(new { id, result });
        public Task RejectAsync(JsonElement id, string message) => WriteAsync(new { id, error = new { code = -32601, message } });

        public async Task<JsonElement> RequestAsync(string method, object parameters)
        {
            int id = Interlocked.Increment(ref _requestId);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = completion;
            try
            {
                await WriteAsync(new { id, method, @params = parameters });
                return await completion.Task.WaitAsync(TimeSpan.FromSeconds(90), _lifetime.Token);
            }
            finally { _pending.TryRemove(id, out _); }
        }

        private async Task WriteAsync(object message)
        {
            await _writeGate.WaitAsync(_lifetime.Token);
            try
            {
                if (_process == null || _process.HasExited) throw new InvalidOperationException("Codex is not connected.");
                if (_socket != null)
                    await _socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, _lifetime.Token);
                else
                {
                    await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
                    await _process.StandardInput.FlushAsync();
                }
            }
            finally { _writeGate.Release(); }
        }

        private async Task ReadOutputAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    string line = _socket == null ? await _process.StandardOutput.ReadLineAsync(_lifetime.Token) : await ReadSocketMessageAsync();
                    if (line == null) break;
                    using var document = JsonDocument.Parse(line);
                    JsonElement root = document.RootElement;
                    if (root.TryGetProperty("method", out var method))
                    {
                        JsonElement data = root.TryGetProperty("params", out var parameters) ? parameters.Clone() : JsonSerializer.SerializeToElement(new { });
                        if (root.TryGetProperty("id", out var serverId)) ServerRequest?.Invoke(serverId.Clone(), method.GetString(), data);
                        else Notification?.Invoke(method.GetString(), data);
                    }
                    else if (root.TryGetProperty("id", out var responseId) && responseId.TryGetInt32(out int id) && _pending.TryGetValue(id, out var completion))
                    {
                        if (root.TryGetProperty("error", out var error)) completion.TrySetException(new InvalidOperationException(error.GetProperty("message").GetString()));
                        else completion.TrySetResult(root.GetProperty("result").Clone());
                    }
                }
                if (!_lifetime.IsCancellationRequested) throw new IOException("Codex disconnected. Your conversation is saved; send again to reconnect.");
            }
            catch (Exception error) when (error is IOException || error is JsonException || error is OperationCanceledException || error is InvalidOperationException || error is WebSocketException || error is ObjectDisposedException)
            {
                foreach (var completion in _pending.Values) completion.TrySetException(error);
                if (!_lifetime.IsCancellationRequested) Failed?.Invoke(error.Message);
            }
        }

        private async Task<string> ReadSocketMessageAsync()
        {
            var buffer = new byte[16384];
            using var message = new MemoryStream();
            ValueWebSocketReceiveResult part;
            do
            {
                part = await _socket.ReceiveAsync(buffer.AsMemory(), _lifetime.Token);
                if (part.MessageType == WebSocketMessageType.Close) return null;
                if (part.MessageType != WebSocketMessageType.Text || message.Length + part.Count > 64L * 1024 * 1024)
                    throw new IOException("Codex returned an invalid app-server message.");
                message.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }

        private async Task ReadErrorsAsync()
        {
            try
            {
                while (!_lifetime.IsCancellationRequested)
                {
                    string line = await _process.StandardError.ReadLineAsync(_lifetime.Token);
                    if (line == null) break;
                    if (_localEndpoint != null && !_localEndpoint.Task.IsCompleted)
                    {
                        var banner = Regex.Replace(line, @"\x1b\[[0-9;]*m", "");
                        var address = Regex.Match(banner, @"listening on:?\s*ws://127\.0\.0\.1:([0-9]{1,5})(?![0-9])");
                        if (address.Success && ushort.TryParse(address.Groups[1].Value, out var port) && port > 0)
                            _localEndpoint.TrySetResult(new Uri($"ws://127.0.0.1:{port}"));
                    }
                    // Runtime diagnostics can contain environment/account fields. Keep them out of chat/history.
                }
            }
            catch (Exception error) when (error is IOException || error is OperationCanceledException || error is ObjectDisposedException) { }
            finally { _localEndpoint?.TrySetException(new IOException("Codex closed before announcing its local endpoint.")); }
        }

        public static string FindExecutable(string name)
        {
            foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            {
                string candidate = Path.Combine(directory.Trim('"'), name);
                if (File.Exists(candidate)) return candidate;
            }
            throw new FileNotFoundException(name + " is not on PATH.");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _lifetime.Cancel();
            _socket?.Dispose();
            foreach (var completion in _pending.Values) completion.TrySetCanceled();
            try { if (_process != null && !_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception error) when (error is InvalidOperationException || error is System.ComponentModel.Win32Exception) { }
            _process?.Dispose();
            _lifetime.Dispose();
        }
    }
}
