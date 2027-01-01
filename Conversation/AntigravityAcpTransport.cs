using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    internal sealed class AcpRpcException : Exception
    {
        public int Code { get; }
        public JsonElement DataValue { get; }

        public AcpRpcException(int code, string message, JsonElement dataValue = default) : base(message)
        {
            Code = code;
            DataValue = dataValue.ValueKind == JsonValueKind.Undefined ? default : dataValue.Clone();
        }
    }

    internal sealed class AntigravityAcpTransport : IDisposable
    {
        private readonly Process _process;
        // No WaitHandle is created. Disposing the semaphore while a writer is unwinding would race its Release.
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2213", Justification = "The managed semaphore must remain usable until pending stdio writers unwind.")]
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new ConcurrentDictionary<long, TaskCompletionSource<JsonElement>>();
        private long _nextId;
        private int _closed;
        public event Action<string, JsonElement> Notification;
        public Func<string, JsonElement, Task<object>> HandleRequest { get; set; }
        public event Action<string> Failed;

        public AntigravityAcpTransport(string executable, string workingDirectory)
        {
            if (!Path.IsPathFullyQualified(executable)) throw new ArgumentException("The agent executable must be an absolute path.", nameof(executable));
            var start = new ProcessStartInfo(executable)
            {
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            start.ArgumentList.Add("acp");
            start.ArgumentList.Add("--disable-telemetry");
            start.ArgumentList.Add("--sandbox");
            start.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";
            foreach (string name in new[] { "GEMINI_API_KEY", "GOOGLE_API_KEY", "ANTHROPIC_API_KEY", "GOOGLE_GENAI_USE_VERTEXAI", "GOOGLE_APPLICATION_CREDENTIALS", "GOOGLE_CLOUD_PROJECT", "GOOGLE_CLOUD_LOCATION" })
                start.Environment.Remove(name);
            foreach (var name in new System.Collections.Generic.List<string>(start.Environment.Keys))
                if (name.StartsWith("AGY_LLM_GATEWAY_", StringComparison.OrdinalIgnoreCase)) start.Environment.Remove(name);
            _process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the Antigravity ACP process.");
            _process.StandardInput.NewLine = "\n";
            _ = ReadLoopAsync();
            _ = DrainErrorAsync();
        }

        public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellationToken = default, Action onSent = null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long id = Interlocked.Increment(ref _nextId);
            var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = completion;
            try
            {
                ThrowIfClosed();
                await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, cancellationToken).ConfigureAwait(false);
                onSent?.Invoke();
                return await completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally { _pending.TryRemove(id, out _); }
        }

        public Task NotifyAsync(string method, object parameters, CancellationToken cancellationToken = default) =>
            SendAsync(new { jsonrpc = "2.0", method, @params = parameters }, cancellationToken);

        private async Task SendAsync(object message, CancellationToken cancellationToken = default)
        {
            string line = JsonSerializer.Serialize(message);
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfClosed();
                cancellationToken.ThrowIfCancellationRequested();
                // Once writing begins, finish the complete frame even if the caller cancels.
                await _process.StandardInput.WriteLineAsync(line).ConfigureAwait(false);
                await _process.StandardInput.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException || ex is ObjectDisposedException || ex is InvalidOperationException)
            {
                Close(ex, true);
                throw;
            }
            finally { _writeLock.Release(); }
        }

        private async Task ReadLoopAsync()
        {
            try
            {
                string line;
                while ((line = await _process.StandardOutput.ReadLineAsync().ConfigureAwait(false)) != null)
                {
                    using var document = JsonDocument.Parse(line);
                    JsonElement message = document.RootElement;
                    if (message.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Invalid ACP message.");
                    if (message.TryGetProperty("method", out var methodElement) && methodElement.ValueKind == JsonValueKind.String)
                    {
                        string method = methodElement.GetString();
                        JsonElement parameters = message.TryGetProperty("params", out var p) ? p.Clone() : default;
                        if (message.TryGetProperty("id", out var inboundId))
                        {
                            JsonElement id = inboundId.Clone();
                            // Approval callbacks can wait for user input while responses continue to arrive.
                            _ = Task.Run(() => RespondAsync(id, method, parameters));
                        }
                        else
                        {
                            try { Notification?.Invoke(method, parameters); } catch { }
                        }
                    }
                    else if (message.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.Number && idElement.TryGetInt64(out long id) && _pending.TryRemove(id, out var completion))
                    {
                        if (message.TryGetProperty("error", out var error))
                        {
                            int code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out int value) ? value : -32603;
                            string detail = error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : "ACP request failed.";
                            completion.TrySetException(new AcpRpcException(code, detail, error.TryGetProperty("data", out var data) ? data : default));
                        }
                        else if (message.TryGetProperty("result", out var result)) completion.TrySetResult(result.Clone());
                        else completion.TrySetException(new InvalidDataException("ACP response has no result or error."));
                    }
                }
                Close(new EndOfStreamException("Antigravity ACP process closed its output."), true);
            }
            catch (Exception ex) { Close(ex, true); }
        }

        private async Task RespondAsync(JsonElement id, string method, JsonElement parameters)
        {
            try
            {
                var handler = HandleRequest;
                if (handler == null) throw new AcpRpcException(-32601, "Method not found.");
                object result = await handler(method, parameters).ConfigureAwait(false);
                await SendAsync(new { jsonrpc = "2.0", id, result }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                var rpc = ex as AcpRpcException;
                try
                {
                    if (rpc != null && rpc.DataValue.ValueKind != JsonValueKind.Undefined)
                        await SendAsync(new { jsonrpc = "2.0", id, error = new { code = rpc.Code, message = rpc.Message, data = rpc.DataValue } }).ConfigureAwait(false);
                    else
                        await SendAsync(new { jsonrpc = "2.0", id, error = new { code = rpc?.Code ?? -32603, message = rpc?.Message ?? "Internal error." } }).ConfigureAwait(false);
                }
                catch { }
            }
        }

        private async Task DrainErrorAsync()
        {
            try { while (await _process.StandardError.ReadLineAsync().ConfigureAwait(false) != null) { } }
            catch (IOException) { }
            catch (ObjectDisposedException) { }
        }

        private void ThrowIfClosed()
        {
            if (Volatile.Read(ref _closed) != 0) throw new ObjectDisposedException(nameof(AntigravityAcpTransport));
        }

        private void Close(Exception error, bool report)
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0) return;
            foreach (var item in _pending)
                if (_pending.TryRemove(item.Key, out var completion)) completion.TrySetException(error);
            try { _process.StandardInput.Close(); } catch { }
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); } catch { }
            if (report) { try { Failed?.Invoke(error.Message); } catch { } }
        }

        public void Dispose()
        {
            Close(new ObjectDisposedException(nameof(AntigravityAcpTransport)), false);
            try { _process.WaitForExit(1000); }
            catch (InvalidOperationException) { }
            _process.Dispose();
        }
    }
}
