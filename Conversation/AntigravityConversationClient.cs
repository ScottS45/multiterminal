using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    internal sealed class AntigravityConversationClient : IDisposable
    {
        internal sealed record Choice(string Id, string DisplayName, string Vendor = null);
        internal sealed record Command(string Name, string Description, string Hint);
        internal sealed record Catalog(Choice[] Models, Choice[] Efforts, string Model, string Effort, bool CanResume, bool CanList, string Account, Command[] Commands);
        internal sealed record NativeSession(string Id, string Directory, string Title, DateTime UpdatedUtc);
        private sealed record Option(string Id, string Current, Choice[] Choices);

        private readonly AntigravityAcpTransport _transport;
        private JsonElement _capabilities;
        private Option _models;
        private Option _efforts;
        private Command[] _commands = [];
        private readonly object _commandGate = new();
        private bool _openingCommands;
        private readonly Dictionary<string, JsonElement> _pendingCommandUpdates = new(StringComparer.Ordinal);
        private bool _legacyModel;
        private bool _initialized;
        private string _sessionId;
        private string _account;
        private string _turn;
        private TaskCompletionSource<string> _steerCompletion;
        internal bool SupportsSteering { get; private set; }
        internal bool HasActivePrompt => _turn != null;
        private int _part;
        private string _previousChunk;
        private bool _acceptReplay;
        private readonly Dictionary<string, (string Title, string Status, string Output)> _toolCalls = new(StringComparer.Ordinal);
        private Func<string, JsonElement, Task<object>> _clientRequest;

        internal event Action<string, JsonElement> Notification;
        internal event Action<Catalog> CatalogChanged;
        internal event Action<string> Failed;
        internal string SessionId => _sessionId;
        internal bool CanPromptWithImages => Flag(Property(_capabilities, "promptCapabilities"), "image");
        private bool StandardInstructions => Property(Property(_capabilities, "sessionCapabilities"), "systemPrompt").ValueKind == JsonValueKind.Object;
        private bool GoogleInstructions => Flag(Property(GoogleMetadata(_capabilities), "systemPrompt"), "append");
        internal bool HasStandingInstructions => StandardInstructions || GoogleInstructions;
        private bool CanLoad => Flag(_capabilities, "loadSession");
        private bool CanResume => CanLoad || Offered("resume");
        private bool CanList => Offered("list");
        internal Catalog CurrentCatalog => new(_models?.Choices ?? [], _efforts?.Choices ?? [], _models?.Current, _efforts?.Current, CanResume, CanList, _account, _commands);

        internal static string FindBinary()
        {
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "agy", "bin", "agy.exe");
            if (File.Exists(installed)) return installed;
            try { return CodexConversationClient.FindExecutable("agy.exe"); }
            catch (FileNotFoundException)
            {
                throw new FileNotFoundException("Install the official Google Antigravity CLI and sign in with a personal Google Account before connecting.");
            }
        }

        internal static void CheckSubscriptionSettings(string settingsPath = null)
        {
            settingsPath ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gemini", "antigravity-cli", "settings.json");
            if (!File.Exists(settingsPath)) return;
            try
            {
                using var settings = JsonDocument.Parse(File.ReadAllText(settingsPath));
                if (settings.RootElement.ValueKind != JsonValueKind.Object)
                    throw new JsonException("Expected an Antigravity settings object.");
                var credits = Property(settings.RootElement, "useG1Credits");
                if (credits.ValueKind is not (JsonValueKind.False or JsonValueKind.Undefined))
                    throw new InvalidOperationException("Turn off Use AI Credits in Antigravity CLI /config before starting a MultiTerminal turn.");
                string authType = Text(Property(settings.RootElement, "auth"), "type");
                if (!string.IsNullOrWhiteSpace(Text(settings.RootElement, "modelProvider")) ||
                    (authType != null && authType != "oauth-personal" && authType != "terminal-login") ||
                    Text(Property(settings.RootElement, "gcp"), "project") != null ||
                    Property(settings.RootElement, "customModelsConfig") is { ValueKind: JsonValueKind.Object } custom && custom.EnumerateObject().Any())
                    throw new InvalidOperationException("MultiTerminal requires the Antigravity CLI personal Google Account and subscription model catalog. Select it in the native CLI.");
            }
            catch (JsonException error)
            {
                throw new InvalidOperationException("Open Antigravity CLI /config to repair its settings before starting a subscription turn.", error);
            }
        }

        internal AntigravityConversationClient(string workingDirectory,
            Func<string, JsonElement, Task<object>> clientRequest = null, string executable = null)
        {
            _clientRequest = clientRequest;
            _transport = new AntigravityAcpTransport(executable ?? FindBinary(), workingDirectory);
            _transport.Notification += OnUpdate;
            _transport.Failed += error => Failed?.Invoke(error);
            _transport.HandleRequest = HandleClientRequest;
        }

        private Task<object> HandleClientRequest(string method, JsonElement data)
        {
            if (_clientRequest != null) return _clientRequest(method, data);
            if (method == "session/request_permission") return Task.FromResult<object>(CancelledOutcome());
            throw new AcpRpcException(-32601, "This Antigravity client does not support " + method + ".");
        }

        internal static object CancelledOutcome() => new { outcome = new { outcome = "cancelled" } };

        private async Task InitializeAsync(CancellationToken token)
        {
            if (_initialized) return;
            var result = await _transport.RequestAsync("initialize", new
            {
                protocolVersion = 1,
                clientInfo = new { name = "multiterminal", title = "MultiTerminal", version = "1.0" },
                clientCapabilities = new { }
            }, token);
            if (Property(result, "protocolVersion").GetInt32() != 1) throw new InvalidOperationException("Antigravity did not negotiate ACP version 1.");
            _capabilities = Property(result, "agentCapabilities");
            string agentName = Text(Property(result, "agentInfo"), "name");
            string agentVersion = Text(Property(result, "agentInfo"), "version");
            SupportsSteering = agentName == "Antigravity ACP Server" && Version.TryParse(agentVersion, out var version)
                && version >= new Version(1, 5, 0);
            _initialized = true;
        }

        internal async Task OpenAsync(string cwd, string nativeId, string instructions, object[] mcpServers,
            bool replayHistory, CancellationToken token, string eagerMcpServer = null)
        {
            await InitializeAsync(token);
            var request = new Dictionary<string, object> { ["cwd"] = cwd, ["mcpServers"] = mcpServers };
            var google = new Dictionary<string, object>();
            // Antigravity lazily loads tool schemas by default. Expose only the small, authorized project bridge eagerly.
            if (eagerMcpServer != null) google["eagerMcpServers"] = new[] { eagerMcpServer };
            if (!string.IsNullOrWhiteSpace(instructions))
            {
                if (StandardInstructions)
                    request["systemPrompt"] = new { mode = "append", content = new[] { new { type = "text", text = instructions } } };
                else if (GoogleInstructions)
                    google["systemPrompt"] = new { append = instructions };
            }
            if (google.Count != 0) request["_meta"] = new { antigravity = google };
            lock (_commandGate) { _commands = []; _pendingCommandUpdates.Clear(); _openingCommands = true; _sessionId = nativeId; }
            if (nativeId != null) request["sessionId"] = nativeId;
            _acceptReplay = replayHistory && nativeId != null;
            if (_acceptReplay) _turn = "agy-history-" + nativeId;
            try
            {
                string method = nativeId == null ? "session/new"
                    : _acceptReplay && CanLoad ? "session/load"
                    : Offered("resume") && !_acceptReplay ? "session/resume"
                    : CanLoad ? "session/load"
                    : throw new InvalidOperationException("This Antigravity CLI does not advertise the requested session recovery capability.");
                var result = await _transport.RequestAsync(method, request, token);
                string returnedId = Text(result, "sessionId");
                if (nativeId != null && returnedId != null && returnedId != nativeId)
                    throw new InvalidOperationException("Antigravity returned a different session ID; reopen the original conversation.");
                lock (_commandGate)
                {
                    _sessionId = returnedId ?? nativeId ?? throw new InvalidOperationException("Antigravity did not return a session ID.");
                    if (Property(result, "availableCommands").ValueKind == JsonValueKind.Array) ReadCommands(result);
                    if (_pendingCommandUpdates.TryGetValue(_sessionId, out var pending)) ReadCommands(pending);
                    _pendingCommandUpdates.Clear();
                    _openingCommands = false;
                }
                var tier = Property(GoogleMetadata(result), "tier");
                string tierId = Text(tier, "id"), tierName = Text(tier, "name");
                if ((tierId + " " + tierName).Contains("enterprise", StringComparison.OrdinalIgnoreCase) ||
                    (tierId + " " + tierName).Contains("payg", StringComparison.OrdinalIgnoreCase) ||
                    (tierId + " " + tierName).Contains("api key", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Antigravity reported a billing route outside the personal Google subscription. Switch accounts in the native CLI.");
                _account = tierName ?? tierId;
                UpdateConfiguration(result);
            }
            finally { lock (_commandGate) { _openingCommands = false; _pendingCommandUpdates.Clear(); } _acceptReplay = false; _turn = null; }
        }

        internal async Task<IReadOnlyList<NativeSession>> ListAsync(string cwd, CancellationToken token)
        {
            await InitializeAsync(token);
            if (!CanList) throw new InvalidOperationException("This Antigravity CLI does not advertise native session listing through ACP.");
            var sessions = new Dictionary<string, NativeSession>(StringComparer.Ordinal);
            var cursors = new HashSet<string>(StringComparer.Ordinal);
            string cursor = null;
            do
            {
                object request = cursor == null ? new { cwd } : new { cwd, cursor };
                var result = await _transport.RequestAsync("session/list", request, token);
                foreach (var entry in Items(Property(result, "sessions")))
                {
                    string id = Text(entry, "sessionId"), directory = Text(entry, "cwd");
                    // Antigravity ACP reports Windows working directories as /C:/path in its session list.
                    if (OperatingSystem.IsWindows() && directory?.Length >= 4 && directory[0] == '/' &&
                        char.IsAsciiLetter(directory[1]) && directory[2] == ':' && directory[3] == '/')
                        directory = directory[1..];
                    if (!string.IsNullOrEmpty(id) && Path.IsPathFullyQualified(directory ?? "") &&
                        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)),
                            Path.TrimEndingDirectorySeparator(cwd), StringComparison.OrdinalIgnoreCase))
                    {
                        DateTime.TryParse(Text(entry, "updatedAt"), null, System.Globalization.DateTimeStyles.AdjustToUniversal, out var updated);
                        sessions[id] = new(id, cwd, Text(entry, "title") ?? "Antigravity conversation", updated);
                    }
                }
                cursor = Text(result, "nextCursor");
            } while (!string.IsNullOrEmpty(cursor) && cursors.Add(cursor));
            return sessions.Values.OrderByDescending(item => item.UpdatedUtc).ToArray();
        }

        internal async Task SelectAsync(string model, string effort, CancellationToken token)
        {
            if (!string.IsNullOrWhiteSpace(model))
            {
                ValidateChoice(_models, model, "model");
                if (model != _models.Current)
                {
                    var response = _legacyModel
                        ? await _transport.RequestAsync("session/set_model", new { sessionId = _sessionId, modelId = model }, token)
                        : await SetOptionAsync(_models.Id, model, token);
                    if (_legacyModel && response.ValueKind is JsonValueKind.Null or JsonValueKind.Object && Property(response, "models").ValueKind == JsonValueKind.Undefined)
                        _models = _models with { Current = model };
                    UpdateConfiguration(response);
                    if (_models?.Current != model) throw new InvalidOperationException("Antigravity did not confirm the requested model.");
                }
            }
            if (!string.IsNullOrWhiteSpace(effort))
            {
                ValidateChoice(_efforts, effort, "reasoning level");
                if (effort != _efforts.Current)
                {
                    UpdateConfiguration(await SetOptionAsync(_efforts.Id, effort, token));
                    if (_efforts?.Current != effort) throw new InvalidOperationException("Antigravity did not confirm the requested reasoning level.");
                }
            }
        }

        private Task<JsonElement> SetOptionAsync(string id, string value, CancellationToken token) =>
            _transport.RequestAsync("session/set_config_option", new { sessionId = _sessionId, configId = id, value }, token);

        private static void ValidateChoice(Option option, string requested, string label)
        {
            if (option == null || !option.Choices.Any(choice => choice.Id == requested))
                throw new InvalidOperationException($"Antigravity did not offer the requested {label} '{requested}' for this session. Choose a currently available option.");
        }

        internal async Task<string> SendAsync(string text, string initialInstructions, IReadOnlyList<ConversationAttachment> attachments,
            string turnId, CancellationToken token = default)
        {
            var prompt = BuildPrompt(text, initialInstructions, attachments);
            _part = 0;
            _previousChunk = null;
            _toolCalls.Clear();
            _turn = turnId;
            try
            {
                var result = await _transport.RequestAsync("session/prompt", new { sessionId = _sessionId, prompt }, token);
                string reason = Text(result, "stopReason") ?? throw new InvalidOperationException("Antigravity returned no turn stop reason.");
                // The original request may finish while its concurrent prompt still streams the session.
                if (_steerCompletion is { } steering) reason = await steering.Task ?? reason;
                return reason;
            }
            catch
            {
                if (_steerCompletion is { } steering) await steering.Task;
                throw;
            }
            finally { _turn = null; }
        }

        // A concurrent ACP prompt steers the active session without changing the primary stream's state.
        internal async Task SteerAsync(string sessionId, string text, IReadOnlyList<ConversationAttachment> attachments, Action onSent = null)
        {
            if (!SupportsSteering || _turn == null || sessionId == null || sessionId != _sessionId)
                throw new InvalidOperationException("The Antigravity turn is no longer steerable.");
            if (_steerCompletion != null) throw new InvalidOperationException("A steering instruction is already being sent.");
            var prompt = BuildPrompt(text, null, attachments);
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _steerCompletion = completion;
            string reason = null;
            try
            {
                var result = await _transport.RequestAsync("session/prompt", new { sessionId, prompt }, onSent: onSent);
                reason = Text(result, "stopReason") ?? throw new InvalidOperationException("Antigravity did not confirm the steering request.");
                if (reason == "cancelled") throw new InvalidOperationException("Antigravity cancelled the steering request.");
            }
            finally
            {
                _steerCompletion = null;
                completion.TrySetResult(reason);
            }
        }

        private List<object> BuildPrompt(string text, string initialInstructions, IReadOnlyList<ConversationAttachment> attachments)
        {
            var prompt = new List<object>();
            if (!string.IsNullOrWhiteSpace(initialInstructions)) prompt.Add(new { type = "text", text = initialInstructions });
            foreach (var file in attachments)
                if (file.IsInlineImage && CanPromptWithImages)
                    prompt.Add(new { type = "image", mimeType = file.Mime, data = Convert.ToBase64String(File.ReadAllBytes(file.Path)) });
                else prompt.Add(new { type = "text", text = file.LocalFileReference() });
            if (!string.IsNullOrWhiteSpace(text)) prompt.Add(new { type = "text", text });
            return prompt;
        }

        internal Task CancelAsync(CancellationToken token) => _sessionId == null ? Task.CompletedTask :
            _transport.NotifyAsync("session/cancel", new { sessionId = _sessionId }, token);

        private void OnUpdate(string method, JsonElement parameters)
        {
            if (method != "session/update") return;
            string session = Text(parameters, "sessionId");
            var update = Property(parameters, "update");
            string kind = Text(update, "sessionUpdate");
            lock (_commandGate)
            {
                if (session != _sessionId)
                {
                    // session/new may emit its command list before it returns the session ID.
                    if (_openingCommands && _sessionId == null && session != null && kind == "available_commands_update" && _pendingCommandUpdates.Count < 8)
                        _pendingCommandUpdates[session] = update.Clone();
                    return;
                }
                if (kind == "available_commands_update") { ReadCommands(update); CatalogChanged?.Invoke(CurrentCatalog); return; }
            }
            if (kind == "config_option_update") { UpdateConfiguration(update); return; }
            if (kind == "usage_update")
            {
                var used = Property(update, "used");
                var size = Property(update, "size");
                if (used.ValueKind == JsonValueKind.Number && used.TryGetInt64(out long tokens) && tokens >= 0 &&
                    size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out long capacity) && capacity > 0)
                    Emit("agy/usage", new { tokens, capacity });
                return;
            }
            if (_turn == null) return;
            var content = Property(update, "content");
            string text = Text(content, "text");
            if (kind is "agent_message_chunk" or "agent_thought_chunk" || (_acceptReplay && kind == "user_message_chunk"))
            {
                if (kind != _previousChunk) { _previousChunk = kind; _part++; }
                string id = _turn + "-" + _part;
                if (text != null)
                {
                    if (kind == "agent_message_chunk") Emit("item/agentMessage/delta", new { itemId = id, delta = text });
                    else if (kind == "agent_thought_chunk") Emit("item/reasoning/summaryTextDelta", new { itemId = id, delta = text });
                    else Emit("agy/replayUser", new { itemId = id, delta = text });
                }
                else if (Text(content, "uri") is string uri)
                    Emit("item/agentMessage/delta", new { itemId = id, delta = "\n" + (Text(content, "name") ?? "Artifact") + ": " + uri + "\n" });
            }
            else if (kind is "tool_call" or "tool_call_update")
            {
                _previousChunk = null;
                string callId = Text(update, "toolCallId");
                if (string.IsNullOrEmpty(callId)) return;
                string id = "agy-tool-" + callId;
                _toolCalls.TryGetValue(callId, out var previous);
                string title = Text(update, "title") ?? previous.Title ?? Text(update, "kind") ?? "Antigravity tool";
                string status = Text(update, "status") ?? previous.Status ?? "in_progress";
                var outputBlocks = Property(update, "content");
                string output = outputBlocks.ValueKind != JsonValueKind.Array ? previous.Output : string.Join("\n", Items(outputBlocks).Select(item =>
                {
                    var block = Property(item, "content");
                    return Text(block, "text") ?? Text(block, "uri") ?? Text(item, "path");
                }).Where(line => !string.IsNullOrEmpty(line)));
                _toolCalls[callId] = (title, status, output);
                Emit(status is "pending" or "in_progress" ? "item/started" : "item/completed",
                    new { item = new { id, type = "antigravityToolCall", name = title, status, output } });
            }
            else if (kind == "plan")
            {
                string plan = string.Join("\n", Items(Property(update, "entries")).Select(item => $"[{Text(item, "status")}] {Text(item, "content")}"));
                Emit("agy/plan", new { id = _turn + "-plan", text = plan });
            }
        }

        private void Emit(string method, object value) => Notification?.Invoke(method, JsonSerializer.SerializeToElement(value));

        private void ReadCommands(JsonElement value)
        {
            var list = Property(value, "availableCommands");
            if (list.ValueKind != JsonValueKind.Array) return;
            _commands = Items(list).Select(item => new Command(Text(item, "name"), Text(item, "description"), Text(Property(item, "input"), "hint")))
                .Where(item => !string.IsNullOrWhiteSpace(item.Name) && item.Name.Length <= 256 &&
                    item.Name.All(ch => !char.IsWhiteSpace(ch) && !char.IsControl(ch) && ch != '/'))
                .GroupBy(item => item.Name, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        }

        private void UpdateConfiguration(JsonElement value)
        {
            var options = Property(value, "configOptions");
            if (options.ValueKind == JsonValueKind.Array)
            {
                _models = ReadOption(options, "model");
                _efforts = ReadOption(options, "thought_level", "effort", "thinking", "thinking_level");
                _legacyModel = false;
            }
            var legacy = Property(value, "models");
            if (_models == null && legacy.ValueKind == JsonValueKind.Object)
            {
                _models = new("model", Text(legacy, "currentModelId"), Items(Property(legacy, "availableModels"))
                    .Select(item => MakeChoice(Text(item, "modelId"), Text(item, "name"), true)).Where(choice => choice.Id != null).ToArray());
                _legacyModel = true;
            }
            CatalogChanged?.Invoke(CurrentCatalog);
        }

        private static Option ReadOption(JsonElement options, string category, params string[] alternateIds)
        {
            foreach (var option in Items(options))
            {
                string id = Text(option, "id");
                if (id == null || Text(option, "type") != "select" ||
                    (Text(option, "category") != category && id != category && !alternateIds.Contains(id))) continue;
                var choices = Items(Property(option, "options")).SelectMany(item => Property(item, "options").ValueKind == JsonValueKind.Array
                    ? Items(Property(item, "options")) : new[] { item });
                return new Option(id, Text(option, "currentValue"), choices.Select(item => MakeChoice(Text(item, "value"), Text(item, "name"), category == "model"))
                    .Where(choice => choice.Id != null).ToArray());
            }
            return null;
        }

        internal static Choice MakeChoice(string id, string name, bool isModel)
        {
            string text = id + " " + name;
            string vendor = !isModel ? null : text.Contains("claude", StringComparison.OrdinalIgnoreCase) ? "Anthropic"
                : text.Contains("gemini", StringComparison.OrdinalIgnoreCase) ? "Google"
                : text.Contains("gpt", StringComparison.OrdinalIgnoreCase) ? "OpenAI" : null;
            return new(id, name ?? id, vendor);
        }

        private bool Offered(string name) => Property(Property(_capabilities, "sessionCapabilities"), name).ValueKind is JsonValueKind.Object or JsonValueKind.True;
        private static JsonElement GoogleMetadata(JsonElement source) => Property(Property(source, "_meta"), "antigravity");
        internal static JsonElement Property(JsonElement source, string name) => source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var value) ? value : default;
        internal static string Text(JsonElement source, string name) => Property(source, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
        internal static IEnumerable<JsonElement> Items(JsonElement source) => source.ValueKind == JsonValueKind.Array ? source.EnumerateArray().ToArray() : [];
        private static bool Flag(JsonElement source, string name) => Property(source, name).ValueKind == JsonValueKind.True;

        public void Dispose() { _clientRequest = null; _transport.Dispose(); }
    }
}
