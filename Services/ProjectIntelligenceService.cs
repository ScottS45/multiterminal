// Local adaptation. Original MultiTerminal MIT license remains in LICENSE.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.MCPServer.Services;

namespace MultiTerminal.Services
{
    public sealed class ProjectIntelligenceRequest
    {
        public string ProjectId { get; set; }
        public string Operation { get; set; } = "status";
        public string Query { get; set; } = "";
        public string Symbol { get; set; } = "";
        public int Limit { get; set; } = 30;
    }

    public sealed class ProjectIntelligenceItem
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Kind { get; set; }
        public string Summary { get; set; }
        public string Path { get; set; }
        public int? Line { get; set; }
        public string Sha256 { get; set; }
        public string EvidenceStatus { get; set; }
    }

    public sealed class ProjectIntelligenceResponse
    {
        public int SchemaVersion { get; set; } = 1;
        public string Scope { get; set; }
        public string ProjectRoot { get; set; }
        public string Provider { get; set; }
        public string Status { get; set; }
        public List<string> Capabilities { get; set; } = new List<string>();
        public JsonElement Freshness { get; set; } = JsonSerializer.SerializeToElement(new { });
        public List<ProjectIntelligenceItem> Items { get; set; } = new List<ProjectIntelligenceItem>();
        public List<JsonElement> Relationships { get; set; } = new List<JsonElement>();
        public List<string> Warnings { get; set; } = new List<string>();
    }

    public sealed class ProjectWikiArtifact
    {
        public string Id { get; set; }
        public string ProjectId { get; set; }
        public string Path { get; set; }
        public string Markdown { get; set; }
    }

    /// <summary>Read-only bridge to explicitly configured local evidence providers. Never indexes or refreshes source.</summary>
    public sealed class ProjectIntelligenceService
    {
        private const int MaxOutput = 262144;
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            MaxDepth = 32
        };
        private readonly MessageBroker _broker;

        public ProjectIntelligenceService(MessageBroker broker)
        {
            _broker = broker ?? throw new ArgumentNullException(nameof(broker));
        }

        private sealed class Configuration
        {
            public int SchemaVersion { get; set; }
            public List<Provider> Providers { get; set; } = new List<Provider>();
            public List<Binding> Projects { get; set; } = new List<Binding>();
        }

        private sealed class Provider
        {
            public string Id { get; set; }
            public string Command { get; set; }
            public List<string> Args { get; set; } = new List<string>();
        }

        private sealed class Binding
        {
            public string ProjectId { get; set; }
            public string Scope { get; set; }
            public string Root { get; set; }
            public string ProviderId { get; set; }
        }

        private sealed class QueryReceipt
        {
            public int SchemaVersion { get; set; } = 1;
            public string ProjectId { get; set; }
            public string Scope { get; set; }
            public string ProjectRoot { get; set; }
            public string Operation { get; set; }
            public string Query { get; set; }
            public string Symbol { get; set; }
            public DateTimeOffset CapturedAt { get; set; }
            public ProjectIntelligenceResponse Response { get; set; }
        }

        private static string Canonical(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
                throw new ArgumentException("An absolute local project path is required.");
            string full = System.IO.Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || new Uri(full).IsUnc)
                throw new ArgumentException("Project intelligence uses local paths only.");
            return System.IO.Path.TrimEndingDirectorySeparator(full);
        }

        private string Resolve(string projectId)
        {
            if (string.IsNullOrWhiteSpace(projectId) || projectId.Length > 160)
                throw new ArgumentException("A registered project ID is required.");
            var entries = _broker.ProjectService?.GetAllRegisteredProjects()
                .Where(entry => string.Equals(entry.Id, projectId, StringComparison.Ordinal)).ToList();
            if (entries == null || entries.Count != 1)
                throw new ArgumentException("Project ID is not uniquely registered.");
            return Canonical(entries[0].Path);
        }

        private static void ValidateRequest(ProjectIntelligenceRequest request)
        {
            if (request == null || !new[] { "status", "search", "impact", "wiki" }.Contains(request.Operation))
                throw new ArgumentException("Operation must be status, search, impact or wiki.");
            if (request.Limit < 1 || request.Limit > 100 || (request.Query?.Length ?? 0) > 2000 || (request.Symbol?.Length ?? 0) > 300)
                throw new ArgumentException("Query, symbol or limit exceeds its bound.");
            if (request.Operation == "search" && string.IsNullOrWhiteSpace(request.Query))
                throw new ArgumentException("Search query is required.");
            if (request.Operation == "impact" && string.IsNullOrWhiteSpace(request.Symbol))
                throw new ArgumentException("Impact symbol is required.");
        }

        public async Task<ProjectIntelligenceResponse> QueryAsync(ProjectIntelligenceRequest request, CancellationToken cancellationToken = default)
        {
            ValidateRequest(request);
            string root = Resolve(request.ProjectId);
            var unavailable = new ProjectIntelligenceResponse { ProjectRoot = root, Status = "unavailable", Provider = "none" };
            string path = System.IO.Path.Combine(CodexEdition.StateRoot, "project-intelligence.json");
            if (!File.Exists(path))
            {
                unavailable.Warnings.Add("No local project intelligence providers are configured.");
                return unavailable;
            }

            if (new FileInfo(path).Length > MaxOutput) throw new InvalidDataException("Provider configuration exceeds its bound.");
            Configuration config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), Json);
            if (config == null || config.SchemaVersion != 1 || config.Providers == null || config.Projects == null || config.Providers.Count > 32 || config.Projects.Count > 512)
                throw new InvalidDataException("Unsupported project intelligence configuration.");
            var bindings = config.Projects.Where(binding => binding != null && binding.ProjectId == request.ProjectId).ToList();
            if (bindings.Count == 0)
            {
                unavailable.Warnings.Add("This registered project has no configured evidence provider.");
                return unavailable;
            }
            string scope = bindings[0].Scope;
            if (string.IsNullOrWhiteSpace(scope) || scope.Length > 100 || bindings.Count > 8 || bindings.Select(binding => binding.ProviderId).Distinct(StringComparer.Ordinal).Count() != bindings.Count)
                throw new InvalidDataException("Invalid or duplicate project scope/provider binding.");
            if (bindings.Any(binding => binding.Scope != scope || !string.Equals(Canonical(binding.Root), root, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Configured scope/root does not match the registered project.");

            var responses = new List<ProjectIntelligenceResponse>();
            foreach (Binding binding in bindings)
            {
                var providers = config.Providers.Where(provider => provider != null && provider.Id == binding.ProviderId).ToList();
                if (providers.Count != 1) throw new InvalidDataException("Provider ID is not uniquely configured.");
                Provider provider = providers[0];
                try
                {
                    responses.Add(await ExecuteAsync(provider, scope, root, request, cancellationToken).ConfigureAwait(false));
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    responses.Add(Failure(provider.Id, scope, root, "Provider timed out; its owned process was stopped."));
                }
                catch (Exception error) when (error is IOException || error is InvalidDataException || error is InvalidOperationException || error is System.ComponentModel.Win32Exception || error is JsonException || error is ArgumentException)
                {
                    responses.Add(Failure(provider.Id, scope, root, "Provider evidence unavailable or rejected (" + error.GetType().Name + ")."));
                }
            }
            // Detect project re-registration during the provider request before returning/caching evidence.
            if (!string.Equals(root, Resolve(request.ProjectId), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Registered project root changed during the request.");
            if (responses.Count == 1)
            {
                await CacheQueryAsync(request, responses[0], cancellationToken).ConfigureAwait(false);
                return responses[0];
            }
            var result = new ProjectIntelligenceResponse
            {
                Scope = scope, ProjectRoot = root, Provider = "multiple",
                Status = responses.All(response => response.Status == "unavailable") ? "unavailable" : "combined",
                Freshness = JsonSerializer.SerializeToElement(new { providers = responses.Select(response => new { response.Provider, response.Status, response.Freshness }) }, Json)
            };
            foreach (var response in responses)
            {
                foreach (var item in response.Items) item.Id = response.Provider + ":" + item.Id;
                result.Relationships.AddRange(response.Relationships.Select(relationship => JsonSerializer.SerializeToElement(new { provider = response.Provider, relationship }, Json)));
                result.Capabilities.AddRange(response.Capabilities);
                result.Warnings.AddRange(response.Warnings.Select(warning => response.Provider + ": " + warning));
            }
            // Share the bounded result budget so an early history provider cannot hide code/schema evidence.
            for (int index = 0; result.Items.Count < request.Limit; index++)
            {
                bool added = false;
                foreach (var response in responses)
                {
                    if (index < response.Items.Count && result.Items.Count < request.Limit)
                    {
                        result.Items.Add(response.Items[index]);
                        added = true;
                    }
                }
                if (!added) break;
            }
            result.Relationships = result.Relationships.Take(200).ToList();
            result.Capabilities = result.Capabilities.Distinct(StringComparer.Ordinal).Take(32).ToList();
            var warnings = result.Warnings.Distinct(StringComparer.Ordinal).ToList();
            result.Warnings = warnings.Take(32).ToList();
            if (warnings.Count > 32) result.Warnings[31] = "Additional provider warnings omitted from this bounded response; inspect providers individually.";
            await CacheQueryAsync(request, result, cancellationToken).ConfigureAwait(false);
            return result;
        }

        private static ProjectIntelligenceResponse Failure(string provider, string scope, string root, string warning)
        {
            return new ProjectIntelligenceResponse { Provider = provider, Scope = scope, ProjectRoot = root, Status = "unavailable", Warnings = new List<string> { warning } };
        }

        private static async Task<string> ReadBoundedAsync(StreamReader reader, int maximum, CancellationToken token)
        {
            var result = new StringBuilder();
            var buffer = new char[2048];
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
            {
                if (result.Length + count > maximum) throw new InvalidDataException("Provider output exceeded its bound.");
                result.Append(buffer, 0, count);
            }
            return result.ToString();
        }

        private static async Task<ProjectIntelligenceResponse> ExecuteAsync(Provider provider, string scope, string root, ProjectIntelligenceRequest request, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(provider.Id) || provider.Id.Length > 100 || provider.Args == null || provider.Args.Count > 64 || provider.Args.Any(argument => argument == null || argument.Length > 4096))
                throw new InvalidDataException("Invalid configured provider.");
            string command = Canonical(provider.Command);
            if (!File.Exists(command) || !string.Equals(System.IO.Path.GetExtension(command), ".exe", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Provider command must be an explicitly configured local executable.");
            var start = new ProcessStartInfo(command)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = System.IO.Path.GetDirectoryName(command)
            };
            foreach (string argument in provider.Args) start.ArgumentList.Add(argument);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            using var process = new Process { StartInfo = start };
            process.Start();
            // A failed stream task stops the process immediately rather than leaving a full pipe blocked.
            Task<string> stdout = ReadBoundedAsync(process.StandardOutput, MaxOutput, timeout.Token);
            Task<string> stderr = ReadBoundedAsync(process.StandardError, 16384, timeout.Token);
            try
            {
                var input = new { schemaVersion = 1, operation = request.Operation, scope, projectRoot = root, query = request.Query ?? "", symbol = request.Symbol ?? "", limit = request.Limit };
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(input, Json).AsMemory(), timeout.Token).ConfigureAwait(false);
                process.StandardInput.Close();
                Task exit = process.WaitForExitAsync(timeout.Token);
                var pending = new List<Task> { stdout, stderr, exit };
                while (pending.Count != 0)
                {
                    Task finished = await Task.WhenAny(pending).ConfigureAwait(false);
                    await finished.ConfigureAwait(false);
                    pending.Remove(finished);
                }
                if (process.ExitCode != 0) throw new InvalidDataException("Provider exited unsuccessfully.");
                var response = JsonSerializer.Deserialize<ProjectIntelligenceResponse>(await stdout.ConfigureAwait(false), Json);
                ValidateResponse(response, provider.Id, scope, root, request.Limit);
                return response;
            }
            finally
            {
                if (!process.HasExited)
                {
                    try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                }
                timeout.Cancel();
                try { await Task.WhenAll(stdout, stderr).ConfigureAwait(false); } catch (Exception) { /* Preserve original failure. */ }
            }
        }

        private static void ValidateResponse(ProjectIntelligenceResponse response, string provider, string scope, string root, int limit)
        {
            if (response == null || response.SchemaVersion != 1 || response.Scope != scope || response.Provider != provider || !string.Equals(Canonical(response.ProjectRoot), root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Provider scope/root/identity mismatch.");
            if (string.IsNullOrWhiteSpace(response.Status) || response.Status.Length > 100 || response.Items == null || response.Items.Count > 100 || response.Relationships == null || response.Relationships.Count > 200 || response.Capabilities == null || response.Capabilities.Count > 32 || response.Warnings == null || response.Warnings.Count > 32 || response.Freshness.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Provider response exceeded normalized bounds.");
            foreach (string text in response.Capabilities.Concat(response.Warnings))
                if (text == null || text.Length > 2000) throw new InvalidDataException("Invalid provider metadata.");
            foreach (var item in response.Items)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.Id) || item.Id.Length > 800 || string.IsNullOrWhiteSpace(item.Title) || item.Title.Length > 500 || (item.Summary?.Length ?? 0) > 8000 || (item.Kind?.Length ?? 0) > 100 || (item.EvidenceStatus?.Length ?? 0) > 100 || item.Line < 1)
                    throw new InvalidDataException("Invalid provider evidence item.");
                if ((item.Path?.Length ?? 0) > 4096) throw new InvalidDataException("Evidence path exceeds its bound.");
                if (!string.IsNullOrWhiteSpace(item.Path)) item.Path = Canonical(item.Path);
                if (!string.IsNullOrWhiteSpace(item.Sha256) && (item.Sha256.Length != 64 || item.Sha256.Any(character => !Uri.IsHexDigit(character))))
                    throw new InvalidDataException("Invalid evidence hash.");
                // The bridge preserves provider labels and never infers currentness from an artifact hash.
                if (string.IsNullOrWhiteSpace(item.EvidenceStatus)) item.EvidenceStatus = "unverified-provider-claim";
            }
            response.Items = response.Items.Take(limit).ToList();
        }

        private string CacheDirectory(string projectId, string category, string scope = null)
        {
            string root = Resolve(projectId);
            string identity = scope == null ? projectId : JsonSerializer.Serialize(new { projectId, root = root.ToUpperInvariant(), scope }, Json);
            string safeId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
            string directory = System.IO.Path.Combine(CodexEdition.LocalRoot, category, safeId);
            // Avoid aliases/reparse points redirecting cache writes into project source or elsewhere.
            for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
                if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Wiki cache cannot traverse reparse points.");
            string full = Canonical(directory);
            string sourcePrefix = root.EndsWith(System.IO.Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? root : root + System.IO.Path.DirectorySeparatorChar;
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase) || full.StartsWith(sourcePrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Wiki cache must be outside project source.");
            return directory;
        }

        private string WikiDirectory(string projectId, string expectedScope = null)
        {
            string root = Resolve(projectId);
            string path = System.IO.Path.Combine(CodexEdition.StateRoot, "project-intelligence.json");
            // Missing/unbound configuration has a distinct namespace from every valid nonempty scope.
            if (!File.Exists(path))
            {
                if (expectedScope != null) throw new InvalidDataException("Project binding changed before wiki caching.");
                return CacheDirectory(projectId, "ProjectWiki", "");
            }
            if (new FileInfo(path).Length > MaxOutput) throw new InvalidDataException("Provider configuration exceeds its bound.");
            Configuration config = JsonSerializer.Deserialize<Configuration>(File.ReadAllText(path), Json);
            if (config == null || config.SchemaVersion != 1 || config.Projects == null || config.Projects.Count > 512)
                throw new InvalidDataException("Unsupported project intelligence configuration.");
            var bindings = config.Projects.Where(binding => binding != null && binding.ProjectId == projectId).ToList();
            if (bindings.Count == 0)
            {
                if (expectedScope != null) throw new InvalidDataException("Project binding changed before wiki caching.");
                return CacheDirectory(projectId, "ProjectWiki", "");
            }
            string scope = bindings[0].Scope;
            if (string.IsNullOrWhiteSpace(scope) || scope.Length > 100 || bindings.Count > 8 || bindings.Any(binding => binding.Scope != scope || !string.Equals(Canonical(binding.Root), root, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Configured scope/root does not match the registered project.");
            if (expectedScope != null && scope != expectedScope) throw new InvalidDataException("Project scope changed before wiki caching.");
            return CacheDirectory(projectId, "ProjectWiki", scope);
        }

        private async Task CacheQueryAsync(ProjectIntelligenceRequest request, ProjectIntelligenceResponse response, CancellationToken token)
        {
            if ((request.Operation != "search" && request.Operation != "impact") || response.Status == "unavailable" || response.Items.Count == 0) return;
            try
            {
                string directory = CacheDirectory(request.ProjectId, "ProjectIntelligence");
                Directory.CreateDirectory(directory);
                var receipt = new QueryReceipt
                {
                    ProjectId = request.ProjectId, Scope = response.Scope, ProjectRoot = response.ProjectRoot,
                    Operation = request.Operation, Query = request.Query, Symbol = request.Symbol,
                    CapturedAt = DateTimeOffset.UtcNow, Response = response
                };
                byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, Json);
                string id = Convert.ToHexString(SHA256.HashData(bytes));
                string path = System.IO.Path.Combine(directory, id + ".json");
                // Receipts retain original labels/freshness and are never rewritten to claim currentness.
                using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await stream.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
                // Only locally enumerated 64-hex receipt filenames beneath the registry-bound, reparse-checked cache are deleted.
#pragma warning disable CA3003
                foreach (string old in Directory.EnumerateFiles(directory, "*.json")
                    .Where(file => IsArtifactId(System.IO.Path.GetFileNameWithoutExtension(file)) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                    .OrderByDescending(file => File.GetLastWriteTimeUtc(file)).ThenBy(file => file, StringComparer.Ordinal).Skip(5))
                    File.Delete(old);
#pragma warning restore CA3003
            }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is UnauthorizedAccessException)
            {
                response.Warnings.Add("Local query receipt cache unavailable; returned evidence is unchanged.");
            }
        }

        private void AppendCachedQueries(StringBuilder markdown, string projectId, string scope, string root)
        {
            string directory = CacheDirectory(projectId, "ProjectIntelligence");
            // CacheDirectory replaces caller IDs with SHA256 names and checks local root, registered source boundaries and reparse ancestors.
#pragma warning disable CA3003
            if (!Directory.Exists(directory)) return;
#pragma warning restore CA3003
            foreach (string path in Directory.EnumerateFiles(directory, "*.json")
                .Where(file => IsArtifactId(System.IO.Path.GetFileNameWithoutExtension(file)) && (File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                .OrderByDescending(file => File.GetLastWriteTimeUtc(file)).ThenBy(file => file, StringComparer.Ordinal).Take(3))
            {
                try
                {
                    // Path is enumerated only from the validated cache; 64-hex names and non-reparse attributes were checked above.
#pragma warning disable CA3003
                    if (new FileInfo(path).Length > 2097152) throw new InvalidDataException("Receipt exceeds its bound.");
                    byte[] bytes = File.ReadAllBytes(path);
#pragma warning restore CA3003
                    string hash = Convert.ToHexString(SHA256.HashData(bytes));
                    if (!string.Equals(hash, System.IO.Path.GetFileNameWithoutExtension(path), StringComparison.Ordinal)) throw new InvalidDataException("Receipt hash mismatch.");
                    QueryReceipt receipt = JsonSerializer.Deserialize<QueryReceipt>(bytes, Json);
                    if (receipt == null || receipt.SchemaVersion != 1 || receipt.ProjectId != projectId || receipt.Scope != scope || !string.Equals(Canonical(receipt.ProjectRoot), root, StringComparison.OrdinalIgnoreCase) || (receipt.Operation != "search" && receipt.Operation != "impact"))
                        throw new InvalidDataException("Receipt scope mismatch.");
                    ValidateResponse(receipt.Response, receipt.Response?.Provider, scope, root, 100);
                    markdown.AppendLine("## Cached technical reference").AppendLine();
                    markdown.AppendLine("Cached historical reference only. This receipt does not establish current technical authority and does not refresh sources or SQL.").AppendLine();
                    var labels = new
                    {
                        cacheEvidenceStatus = "cached-historical-reference", currentTechnicalAuthority = false,
                        originalStatus = receipt.Response.Status, originalFreshness = receipt.Response.Freshness,
                        receipt.CapturedAt, receipt.Operation, receipt.Query, receipt.Symbol, receiptSha256 = hash
                    };
                    markdown.AppendLine("```json").AppendLine(JsonSerializer.Serialize(labels, Json).Replace("`", "\\u0060")).AppendLine("```").AppendLine();
                    markdown.AppendLine("Receipt: " + Plain(path)).AppendLine();
                    foreach (var item in receipt.Response.Items.OrderBy(item => item.Id, StringComparer.Ordinal).Take(4))
                    {
                        markdown.AppendLine("### " + Plain(item.Title)).AppendLine();
                        string excerpt = item.Summary ?? "";
                        if (excerpt.Length > 600) excerpt = excerpt.Substring(0, 600) + " [Excerpt; full evidence in receipt]";
                        markdown.AppendLine(Plain(excerpt)).AppendLine();
                        markdown.AppendLine("- Evidence: cached-historical-reference");
                        markdown.AppendLine("- Original evidence: " + Plain(item.EvidenceStatus));
                        markdown.AppendLine("- Source: " + Plain(item.Path ?? "Not supplied") + (item.Line.HasValue ? ":" + item.Line.Value : ""));
                        markdown.AppendLine("- SHA256: " + Plain(item.Sha256 ?? "Not supplied"));
                        markdown.AppendLine("- Record: " + Plain(item.Id)).AppendLine();
                    }
                    markdown.AppendLine("Cached receipt contains " + receipt.Response.Items.Count + " evidence items and " + receipt.Response.Relationships.Count + " relationships; at most 4 item excerpts are shown above. Full original evidence remains in the cited receipt.").AppendLine();
                }
                catch (Exception error) when (error is IOException || error is InvalidDataException || error is JsonException || error is ArgumentException)
                {
                    markdown.AppendLine("Warning: A cached query receipt was rejected; no authority was inferred from it.").AppendLine();
                }
            }
        }

        public async Task<ProjectWikiArtifact> WriteWikiAsync(ProjectIntelligenceRequest request, CancellationToken cancellationToken = default)
        {
            if (request == null) throw new ArgumentException("Wiki request is required.");
            request.Operation = "wiki";
            ProjectIntelligenceResponse evidence = await QueryAsync(request, cancellationToken).ConfigureAwait(false);
            if (evidence.Status == "unavailable") throw new InvalidOperationException("Wiki evidence is unavailable; configure a local provider.");
            string topic = string.IsNullOrWhiteSpace(request.Query) ? "overview" : request.Query.Trim();
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(topic)));
            var markdown = new StringBuilder();
            markdown.AppendLine("# " + Plain(topic)).AppendLine();
            markdown.AppendLine("Project: " + Plain(request.ProjectId));
            markdown.AppendLine("Scope: " + Plain(evidence.Scope));
            markdown.AppendLine("Root: " + Plain(evidence.ProjectRoot));
            markdown.AppendLine("Provider: " + Plain(evidence.Provider));
            markdown.AppendLine("Status: " + Plain(evidence.Status)).AppendLine();
            markdown.AppendLine("This is a deterministic evidence cache. Historical evidence remains historical. Provider currentness claims require source/lease verification before technical use.").AppendLine();
            markdown.AppendLine("Evidence pointers: retained query receipts are under " + Plain(CacheDirectory(request.ProjectId, "ProjectIntelligence")) + "; cited original source files retain full evidence.").AppendLine();
            markdown.AppendLine("## Freshness").AppendLine().AppendLine("```json").AppendLine(evidence.Freshness.GetRawText().Replace("`", "\\u0060")).AppendLine("```").AppendLine();
            foreach (var item in evidence.Items.OrderBy(item => item.Id, StringComparer.Ordinal))
            {
                markdown.AppendLine("## " + Plain(item.Title)).AppendLine();
                string excerpt = item.Summary ?? "";
                if (excerpt.Length > 1200) excerpt = excerpt.Substring(0, 1200) + " [Excerpt; full evidence remains in the cited source]";
                markdown.AppendLine(Plain(excerpt)).AppendLine();
                markdown.AppendLine("- Evidence: " + Plain(item.EvidenceStatus));
                markdown.AppendLine("- Kind: " + Plain(item.Kind));
                markdown.AppendLine("- Source: " + Plain(item.Path ?? "Not supplied") + (item.Line.HasValue ? ":" + item.Line.Value : ""));
                markdown.AppendLine("- SHA256: " + Plain(item.Sha256 ?? "Not supplied"));
                markdown.AppendLine("- Record: " + Plain(item.Id)).AppendLine();
            }
            if (evidence.Relationships.Count != 0)
                markdown.AppendLine("## Relationships").AppendLine().AppendLine("```json").AppendLine(JsonSerializer.Serialize(evidence.Relationships, Json).Replace("`", "\\u0060")).AppendLine("```").AppendLine();
            foreach (string warning in evidence.Warnings) markdown.AppendLine("Warning: " + Plain(warning));
            AppendCachedQueries(markdown, request.ProjectId, evidence.Scope, evidence.ProjectRoot);
            // Preserve the opening scope/currentness contract and stop at a complete line.
            string rendered = BriefMarkdown(markdown.ToString());
            if (!string.Equals(Resolve(request.ProjectId), evidence.ProjectRoot, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Registered project root changed before wiki caching.");
            string directory = WikiDirectory(request.ProjectId, evidence.Scope);
            Directory.CreateDirectory(directory);
            string path = System.IO.Path.Combine(directory, id + ".md");
            // Directory is registry/root/scope bound and reparse checked; leaf is a computed topic SHA256, temporary leaf is a new GUID.
#pragma warning disable CA3003
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Wiki artifact cannot be a link.");
            string temporary = System.IO.Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                await File.WriteAllTextAsync(temporary, rendered, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
                File.Move(temporary, path, overwrite: true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
#pragma warning restore CA3003
            return new ProjectWikiArtifact { Id = id, ProjectId = request.ProjectId, Path = path, Markdown = rendered };
        }

        private static string BriefMarkdown(string markdown)
        {
            const int maximum = 16000;
            if (markdown.Length <= maximum) return markdown;
            const string note = "\n\n[Wiki excerpt truncated. Consult the retained query receipt directory and original source evidence cited above for complete details.]\n";
            int boundary = markdown.LastIndexOf('\n', maximum - note.Length - 12);
            string excerpt = boundary < 0 ? "" : markdown.Substring(0, boundary + 1);
            // A long freshness JSON line may be the boundary: keep the fenced block well formed.
            int fences = excerpt.Split(new[] { "```" }, StringSplitOptions.None).Length - 1;
            if ((fences & 1) != 0) excerpt += "```\n";
            return excerpt + note;
        }

        private static string Plain(string text)
        {
            return (text ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\\", "\\\\").Replace("`", "\\`").Replace("<", "&lt;").Replace(">", "&gt;").Replace("[", "\\[").Replace("]", "\\]").Replace("#", "\\#");
        }

        public IReadOnlyList<ProjectWikiArtifact> ListWiki(string projectId)
        {
            string directory = WikiDirectory(projectId);
            // WikiDirectory hashes registry ID/current canonical root/configured scope and rejects reparse ancestors and source-root caches.
#pragma warning disable CA3003
            if (!Directory.Exists(directory)) return Array.Empty<ProjectWikiArtifact>();
            return Directory.EnumerateFiles(directory, "*.md").Where(path => IsArtifactId(System.IO.Path.GetFileNameWithoutExtension(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0)
                .OrderBy(path => path, StringComparer.Ordinal).Take(100).Select(path => new ProjectWikiArtifact { Id = System.IO.Path.GetFileNameWithoutExtension(path), ProjectId = projectId, Path = path }).ToList();
#pragma warning restore CA3003
        }

        private static bool IsArtifactId(string id) => id != null && id.Length == 64 && id.All(Uri.IsHexDigit);

        public ProjectWikiArtifact GetWiki(string projectId, string artifactId)
        {
            if (!IsArtifactId(artifactId)) throw new ArgumentException("Artifact ID must be a topic hash.");
            string path = System.IO.Path.Combine(WikiDirectory(projectId), artifactId.ToUpperInvariant() + ".md");
            // Current registry/root/scope selects the namespace; the caller leaf is restricted to exactly 64 hexadecimal characters.
#pragma warning disable CA3003
            if (!File.Exists(path)) throw new FileNotFoundException("Project wiki artifact not found.");
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).Length > 2097152) throw new InvalidDataException("Invalid wiki artifact.");
            return new ProjectWikiArtifact { Id = artifactId, ProjectId = projectId, Path = path, Markdown = File.ReadAllText(path) };
#pragma warning restore CA3003
        }
    }
}
