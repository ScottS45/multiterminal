using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed class ChatGptResponsesClient
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        private readonly Func<CancellationToken, Task<string>> _getToken;
        private readonly HttpClient _http;

        public ChatGptResponsesClient(ChatGptAuth auth)
        {
            if (auth == null) throw new ArgumentNullException(nameof(auth));
            _getToken = auth.GetAccessTokenAsync;
            _http = Http;
        }

        internal ChatGptResponsesClient(Func<CancellationToken, Task<string>> getToken, HttpClient http)
        {
            _getToken = getToken ?? throw new ArgumentNullException(nameof(getToken));
            _http = http ?? throw new ArgumentNullException(nameof(http));
        }

        public async Task StreamAsync(string model, object input, string instructions, Action<string> onDelta, CancellationToken cancellationToken = default)
        {
            await SendAsync(model, input, instructions, null, onDelta, cancellationToken);
        }

        public async Task StreamWithToolsAsync(string model, object input, string instructions, object tools,
            Func<string, string, CancellationToken, Task<string>> executeTool, Action<string> onDelta,
            CancellationToken cancellationToken = default)
        {
            if (executeTool == null) throw new ArgumentNullException(nameof(executeTool));
            var definitions = JsonSerializer.SerializeToElement(tools);
            if (definitions.ValueKind != JsonValueKind.Array || definitions.GetArrayLength() == 0)
                throw new ArgumentException("Tools must be a nonempty array of function definitions.", nameof(tools));
            var namespacedTools = new[] { new { type = "namespace", name = "multiterminal", description = "Tools for the current MultiTerminal project.", tools = definitions } };
            var initial = JsonSerializer.SerializeToElement(input);
            var items = new List<object>();
            if (initial.ValueKind == JsonValueKind.Array)
                foreach (var item in initial.EnumerateArray()) items.Add(item.Clone());
            else if (initial.ValueKind == JsonValueKind.String)
                items.Add(new { role = "user", content = initial.GetString() });
            else throw new ArgumentException("Input must be a string or an array of response items.", nameof(input));

            for (int round = 0; round < 32; round++)
            {
                var output = await SendAsync(model, items, instructions, namespacedTools, onDelta, cancellationToken);
                var calls = new List<JsonElement>();
                foreach (var item in output)
                {
                    items.Add(item);
                    if (item.TryGetProperty("type", out var type) && type.GetString() == "function_call") calls.Add(item);
                }
                if (calls.Count == 0) return;

                // Preserve output items and match each result by call_id when storage is disabled.
                foreach (var call in calls)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string callId = call.GetProperty("call_id").GetString();
                    string name = call.GetProperty("name").GetString();
                    string arguments = call.GetProperty("arguments").GetString();
                    if (string.IsNullOrEmpty(callId) || string.IsNullOrEmpty(name))
                        throw new InvalidOperationException("ChatGPT returned an invalid function call.");
                    string result;
                    try
                    {
                        if (!call.TryGetProperty("namespace", out var toolNamespace) || toolNamespace.GetString() != "multiterminal")
                            throw new InvalidOperationException("Unknown tool namespace.");
                        result = await executeTool(name, arguments, cancellationToken) ?? "";
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                    catch (Exception ex) { result = JsonSerializer.Serialize(new { error = ex.Message }); }
                    items.Add(new { type = "function_call_output", call_id = callId, output = result });
                }
            }
            throw new InvalidOperationException("ChatGPT exceeded the function-call round limit.");
        }

        private async Task<List<JsonElement>> SendAsync(string model, object input, string instructions, object tools,
            Action<string> onDelta, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _getToken(cancellationToken));
            object body = tools == null
                ? new { model, input, instructions, store = false, stream = true }
                : new { model, input, instructions, store = false, stream = true, tools };
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                string error = await response.Content.ReadAsStringAsync(cancellationToken);
                string requestId = response.Headers.TryGetValues("x-request-id", out var ids) ? string.Join(", ", ids) : "unavailable";
                throw new HttpRequestException($"ChatGPT request failed (HTTP {(int)response.StatusCode}, request ID {requestId}): {error}", null, response.StatusCode);
            }
            using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return await ReadOutputAsync(stream, onDelta, cancellationToken);
        }

        internal static async Task ReadStreamAsync(Stream stream, Action<string> onDelta, CancellationToken cancellationToken)
        {
            await ReadOutputAsync(stream, onDelta, cancellationToken);
        }

        private static async Task<List<JsonElement>> ReadOutputAsync(Stream stream, Action<string> onDelta, CancellationToken cancellationToken)
        {
            using var reader = new StreamReader(stream);
            var data = new StringBuilder();
            List<JsonElement> output = null;
            while (true)
            {
                string line = await reader.ReadLineAsync(cancellationToken);
                if (line == null) break;
                if (line.Length == 0)
                {
                    if (data.Length == 0) continue;
                    string eventData = data.ToString();
                    data.Clear();
                    if (eventData == "[DONE]") continue;
                    using var doc = JsonDocument.Parse(eventData);
                    var root = doc.RootElement;
                    string type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
                    if (type == "response.output_text.delta" && root.TryGetProperty("delta", out var delta))
                        onDelta?.Invoke(delta.GetString());
                    else if (type == "response.completed")
                    {
                        output = new List<JsonElement>();
                        if (root.TryGetProperty("response", out var response) && response.TryGetProperty("output", out var responseOutput))
                            foreach (var item in responseOutput.EnumerateArray()) output.Add(item.Clone());
                    }
                    else if (type == "response.failed" || type == "response.incomplete" || type == "error")
                        throw new InvalidOperationException("ChatGPT response ended with " + type + ": " + eventData);
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    string value = line.Substring(5);
                    data.Append(value.StartsWith(" ", StringComparison.Ordinal) ? value.Substring(1) : value);
                }
            }
            return output ?? throw new InvalidOperationException("ChatGPT stream ended before response.completed.");
        }
    }
}
