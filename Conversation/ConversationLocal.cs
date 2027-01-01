using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace MultiTerminal.Conversation
{
    public sealed partial class ConversationDocument
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Reliability", "CA2213", Justification = "RunLocalTurnAsync owns and disposes the linked token source after cancellation.")]
        private CancellationTokenSource _localTurn;

        // The helper owns inference and the GPU queue. Closing stdin also cancels
        // the job if the parent disappears while the model is still working.
        private async Task<string> RunLocalTurnAsync(CancellationToken deadline)
        {
            string id = "local-" + Guid.NewGuid().ToString("N");
            string card = "";
            LocalExtraction extraction = null;
            if (!string.IsNullOrEmpty(_session.LinkedTaskId))
            {
                var task = _broker.GetTask(_session.LinkedTaskId);
                if (task == null || task.ProjectId != ProjectId)
                    throw new InvalidOperationException("The linked task is unavailable.");
                if (_session.Delegation != null && ManagedDelegationPolicy.ValidateTask(task, ProjectId, null, _session.ProfileId) is { } error)
                    throw new InvalidOperationException(error);
                card = $"Review only. Task {task.Id}: {task.Title}\n{task.Description}";
                if (_session.Delegation?.State == "running" &&
                    (ManagedDelegationPolicy.AutomaticLocal(_session.ProfileId) ||
                     ManagedDelegationPolicy.Same(_session.ProfileId, ManagedDelegationPolicy.LocalReasoningId)))
                    extraction = LocalExtraction.Parse(task.Description, ProjectId);
            }
            var request = extraction?.Request(_session.WorkingDirectory, "project", _session.ProfileId,
                    _session.Delegation?.WorkloadClass) ??
                BuildLocalRequest(_session, card, _session.Messages.Last().Text,
                    _session.Messages.SkipLast(1).Where(m => m.Role is "user" or "assistant")
                        .TakeLast(8).Select(m => m.Role + ": " + m.Text).ToArray());
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(deadline);
            _localTurn = cancellation;
            var profile = ManagedDelegationPolicy.LocalProfile(_session.ProfileId) ?? ManagedDelegationPolicy.LocalReviewer();
            SetStatus($"Working locally · {profile.DisplayName} (advisory)");
            try
            {
                var (delta, captured) = await _localClient.SendAsync(request, cancellation.Token, _project.Path, extraction);
                if (captured != null) _pendingExtraction = captured;
                HandleNotification("item/agentMessage/delta", JsonSerializer.SerializeToElement(new { itemId = id, delta }));
                HandleNotification("turn/completed", JsonSerializer.SerializeToElement(new { turn = new { id, status = "completed" } }));
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                HandleNotification("turn/completed", JsonSerializer.SerializeToElement(new { turn = new { id, status = "stopped" } }));
            }
            finally { _localTurn = null; }
            return id;
        }

        private readonly LocalClient _localClient = new();
        private LocalExtractionResult _pendingExtraction;

        internal static Dictionary<string, object> BuildLocalRequest(ConversationSession session, string card, string text, string[] history)
        {
            var request = new Dictionary<string, object>
            {
                ["folder"] = session.WorkingDirectory, ["card"] = card,
                ["work_kind"] = string.IsNullOrEmpty(card) ? "unknown" : "project",
                ["text"] = text, ["history"] = history
            };
            AddLocalProfileRoute(request, session.ProfileId, session.Delegation?.WorkloadClass);
            return request;
        }

        // Omission leaves selection to the local helper. Sending a profile pins the selection.
        internal static void AddLocalProfileRoute(Dictionary<string, object> request, string profileId, string workloadClass)
        {
            if (ManagedDelegationPolicy.AutomaticLocal(profileId))
            {
                if (workloadClass != null) request["workload_class"] = workloadClass;
            }
            else request["profile"] = (ManagedDelegationPolicy.LocalProfile(profileId) ?? ManagedDelegationPolicy.LocalReviewer()).PreferredModel;
        }

        internal sealed class LocalClient : IDisposable
        {
            private Process child;

            // Receipt fields describe execution after routing, including any fallback.
            internal static string FormatLocalReceipt(JsonElement data)
            {
                var details = new List<string> { "Local advisory", String(data, "role") };
                details.Add(String(data, "actual_worker"));
                details.Add(String(data, "actual_engine", String(data, "provider")));
                details.Add(String(data, "actual_model", String(data, "model")));
                // Report the sampled adapter and admission resources alongside the execution receipt.
                if (data.TryGetProperty("resources_start", out var resources) && resources.ValueKind == JsonValueKind.Object)
                {
                    details.Add(String(resources, "gpu_name"));
                    if (resources.TryGetProperty("ram_free_mib", out var ram) && ram.ValueKind == JsonValueKind.Number)
                        details.Add($"RAM free at start {ram.GetRawText()} MiB");
                    if (resources.TryGetProperty("vram_free_mib", out var vram) && vram.ValueKind == JsonValueKind.Number)
                        details.Add($"VRAM free at start {vram.GetRawText()} MiB");
                }
                if (data.TryGetProperty("num_predict", out var budget) && budget.ValueKind == JsonValueKind.Number)
                    details.Add($"Output budget {budget.GetRawText()} tokens");
                if ((data.TryGetProperty("actual_think", out var thinking) ||
                     data.TryGetProperty("think", out thinking)) &&
                    thinking.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    details.Add(thinking.GetBoolean() ? "Thinking on" : "Thinking off");
                if (data.TryGetProperty("warm", out var warm) && warm.ValueKind == JsonValueKind.True)
                    details.Add("Resident model reused");
                if (String(data, "fallback_reason", String(data, "fallback")) is { Length: > 0 } fallback)
                    details.Add(String(data, "fallback_from") is { Length: > 0 } from
                        ? $"Fallback from {from}: {fallback}"
                        : "Fallback: " + fallback);
                if (data.TryGetProperty("cached_prompt_tokens", out var cached) && cached.ValueKind == JsonValueKind.Number)
                    details.Add($"Cached prompt {cached.GetRawText()} tokens");
                foreach (var (field, label) in new[] {
                    ("prompt_eval_ms", "Prompt"),
                    ("queue_ms", "Queue"), ("model_load_ms", "Load"), ("generation_ms", "Generation"),
                    ("worker_ms", "Worker")
                })
                {
                    if (data.TryGetProperty(field, out var timing) && timing.ValueKind == JsonValueKind.Number)
                        details.Add($"{label} {timing.GetRawText()} ms");
                }
                details.Add(String(data, "job_id"));
                return string.Join(" | ", details.Where(value => !string.IsNullOrEmpty(value)));
            }

            public void Dispose()
            {
                if (child == null) return;
                child.StandardInput.Close();
                child.Dispose();
                child = null;
            }

            private static Process Start(string projectRoot)
            {
                string root = MultiTerminal.Services.CodexEdition.CompanionToolsRoot;
                var start = new ProcessStartInfo(Path.Combine(root, @"environments\analysis\Scripts\python.exe"))
                {
                    WorkingDirectory = root, CreateNoWindow = true, UseShellExecute = false,
                    RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardInputEncoding = new UTF8Encoding(false)
                };
                // Bind the child to the owning project, never to a model-supplied path.
                start.Environment["MULTITERMINAL_PROJECT_ROOT"] = projectRoot ?? "";
                start.ArgumentList.Add("-IB");
                start.ArgumentList.Add(Path.Combine(root, @"integrations\mt_local_turn.py"));
                var process = Process.Start(start);
                process.BeginErrorReadLine();
                return process;
            }

            // Accept only the explicitly requested fixed check, never a generic failed bridge response.
            internal static string FormatSelectorRegression(JsonElement data, JsonElement request)
            {
                string status = String(data, "status");
                var (tool, label, expectedTotal) = String(request, "text")?.Trim() switch
                {
                    "/agent --test choose_tool" => ("choose_tool_regression", "selector regression", 7),
                    "/agent --test compile_advisor" => ("advisor_compile", "advisor compilation", 1),
                    _ => (null, null, 0)
                };
                if (tool == null ||
                    (status != "passed" && status != "failed") ||
                    !data.TryGetProperty("tool_step", out var step) || step.ValueKind != JsonValueKind.Object ||
                    String(step, "tool") != tool ||
                    !step.TryGetProperty("model_selected", out var selected) || selected.ValueKind != JsonValueKind.False ||
                    !data.TryGetProperty("verification", out var verification) || verification.ValueKind != JsonValueKind.Object ||
                    !verification.TryGetProperty("passed", out var passValue) || !passValue.TryGetInt32(out int passed) ||
                    !verification.TryGetProperty("total", out var totalValue) || !totalValue.TryGetInt32(out int total) ||
                    total != expectedTotal || passed < 0 || passed > total || (status == "passed") != (passed == total))
                    return null;
                string digest = String(verification, "source_sha256", "");
                if (digest.Length != 64 || digest.Any(c => !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))))
                    return null;
                return $"Local deterministic {label}: {status} | {passed}/{total} passed | source SHA-256: {digest}";
            }

            public async Task<(string Display, LocalExtractionResult Extraction)> SendAsync(object request, CancellationToken stop,
                string projectRoot = null, LocalExtraction extraction = null)
            {
                stop.ThrowIfCancellationRequested();
                if (child?.HasExited == true) Dispose();
                child ??= Start(projectRoot);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                timeout.CancelAfter(TimeSpan.FromMinutes(4));
                try
                {
                    await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
                    var line = await child.StandardOutput.ReadLineAsync(timeout.Token);
                    if (line == null)
                        throw new InvalidOperationException("Local AI bridge failed. Check the AI Tools installation.");
                    using var response = JsonDocument.Parse(line);
                    var data = response.RootElement;
                    string status = data.GetProperty("status").GetString();
                    if (status != "pending_review")
                    {
                        string evidence = FormatSelectorRegression(data, JsonSerializer.SerializeToElement(request));
                        if (evidence != null) return (evidence, null);
                        string failure = String(data, "failure_reason");
                        string error = String(data, "error", "");
                        if (!string.IsNullOrEmpty(failure) && !string.Equals(failure, error, StringComparison.Ordinal))
                            error = string.IsNullOrEmpty(error) ? failure : $"{failure}. {error}";
                        throw new InvalidOperationException("Local AI " + status + ". " + error);
                    }
                    int omitted = data.GetProperty("omitted").GetInt32();
                    string note = omitted > 0 ? $" | {omitted} recent messages omitted" : "";
                    string sources = data.GetProperty("sources").ValueKind == JsonValueKind.Array && data.GetProperty("sources").GetArrayLength() > 0
                        ? "\n\nSources\n```json\n" + data.GetProperty("sources").GetRawText() + "\n```" : "";
                    string display = String(data, "answer") + sources + "\n\n" + FormatLocalReceipt(data) + note;
                    return (display, extraction?.Capture(data));
                }
                catch (OperationCanceledException)
                {
                    Dispose();
                    if (!stop.IsCancellationRequested) throw new TimeoutException("Local AI timed out.");
                    throw;
                }
                catch (IOException) { Dispose(); throw; }
            }
        }
    }
}
