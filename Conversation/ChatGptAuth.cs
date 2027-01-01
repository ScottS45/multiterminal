using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MultiTerminal.Services;

namespace MultiTerminal.Conversation
{
    public sealed class ChatGptAuth
    {
        private const string Resource = "https://api.openai.com/v1";
        private const string TokenUrl = "https://auth.openai.com/api/accounts/oauth/token";
        private static readonly HttpClient Http = new HttpClient();
        private readonly string _directory;
        private string CredentialPath => Path.Combine(_directory, "credentials.dat");
        private sealed class Credential
        {
            public string ClientId { get; set; }
            public string Subject { get; set; }
            public string Email { get; set; }
            public string IdToken { get; set; }
            public string AccessToken { get; set; }
            public string RefreshToken { get; set; }
            public string Scope { get; set; }
            public DateTimeOffset ExpiresAt { get; set; }
        }
        public ChatGptAuth() : this(Path.Combine(CodexEdition.LocalRoot, "ChatGptAuth")) { }
        public ChatGptAuth(string directory) { _directory = directory; }
        private static string B64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        private static byte[] UnB64(string value)
        {
            string s = value.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '='));
        }
        private static string RandomValue() => B64(RandomNumberGenerator.GetBytes(32));
        private static string Text(JsonElement e, string key) => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        private Credential Load() => File.Exists(CredentialPath) ? JsonSerializer.Deserialize<Credential>(ProtectedData.Unprotect(File.ReadAllBytes(CredentialPath), null, DataProtectionScope.CurrentUser)) : null;
        private void Save(Credential value)
        {
            Directory.CreateDirectory(_directory);
            string temp = CredentialPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(value), null, DataProtectionScope.CurrentUser));
                File.Move(temp, CredentialPath, true);
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }
        private string HostId()
        {
            Directory.CreateDirectory(_directory);
            string path = Path.Combine(_directory, "host-id.txt");
            if (!File.Exists(path))
            {
                string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temporary, "urn:uuid:" + Guid.NewGuid());
                    try { File.Move(temporary, path, false); }
                    catch (IOException) when (File.Exists(path)) { }
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
            string host = File.ReadAllText(path).Trim();
            if (!host.StartsWith("urn:uuid:", StringComparison.Ordinal) || !Guid.TryParse(host.Substring(9), out _))
                throw new InvalidOperationException("The saved ChatGPT host ID is invalid.");
            return host;
        }
        private static string Query(Dictionary<string, string> values) => string.Join("&", values.Where(x => x.Value != null).Select(x => Uri.EscapeDataString(x.Key) + "=" + Uri.EscapeDataString(x.Value)));
        private async Task<JsonDocument> TokenAsync(Dictionary<string, string> values, CancellationToken ct)
        {
            using var content = new FormUrlEncodedContent(values);
            using var response = await Http.PostAsync(TokenUrl, content, ct);
            response.EnsureSuccessStatusCode();
            return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        }
        private async Task<(string Subject, string Email)> ValidateAsync(string token, string clientId, string nonce, CancellationToken ct)
        {
            var parts = token?.Split('.');
            if (parts == null || parts.Length != 3) throw new InvalidOperationException("Invalid ID token.");
            using var header = JsonDocument.Parse(UnB64(parts[0]));
            using var payload = JsonDocument.Parse(UnB64(parts[1]));
            if (Text(header.RootElement, "alg") != "RS256") throw new InvalidOperationException("Unexpected ID token algorithm.");
            using var keys = JsonDocument.Parse(await Http.GetStringAsync("https://auth.openai.com/.well-known/jwks.json", ct));
            var key = keys.RootElement.GetProperty("keys").EnumerateArray().FirstOrDefault(k => Text(k, "kid") == Text(header.RootElement, "kid") && Text(k, "kty") == "RSA");
            if (key.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("ID token signing key unavailable.");
            using var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = UnB64(Text(key, "n")), Exponent = UnB64(Text(key, "e")) });
            if (!rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), UnB64(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)) throw new InvalidOperationException("ID token signature invalid.");
            var p = payload.RootElement;
            bool audience = p.TryGetProperty("aud", out var a) && (a.ValueKind == JsonValueKind.String ? a.GetString() == clientId : a.ValueKind == JsonValueKind.Array && a.EnumerateArray().Any(v => v.ValueKind == JsonValueKind.String && v.GetString() == clientId));
            string authorizedParty = Text(p, "azp");
            bool multipleAudiences = a.ValueKind == JsonValueKind.Array && a.GetArrayLength() > 1;
            if (Text(p, "iss") != "https://auth.openai.com" || !audience ||
                (multipleAudiences && authorizedParty != clientId) ||
                (authorizedParty != null && authorizedParty != clientId) ||
                Text(p, "nonce") != nonce || !p.TryGetProperty("exp", out var exp) ||
                exp.GetInt64() <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() || string.IsNullOrEmpty(Text(p, "sub")))
                throw new InvalidOperationException("ID token claims invalid.");
            return (Text(p, "sub"), Text(p, "email"));
        }
        public async Task SignInAsync(CancellationToken ct = default)
        {
            var existing = Load();
            string host = HostId(), state = RandomValue(), nonce = RandomValue(), verifier = RandomValue();
            string challenge = B64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            using var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            string redirect = $"http://127.0.0.1:{port}/auth/callback";
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            var values = new Dictionary<string, string>
            {
                ["client_id"] = existing?.ClientId ?? "dynamic_agent_client",
                ["agent_name_hint"] = existing == null ? "MultiTerminal" : null,
                ["ext_agent_host_id"] = host,
                ["id_token_hint"] = existing?.IdToken,
                ["login_hint"] = existing?.Email,
                ["response_type"] = "code",
                ["redirect_uri"] = redirect,
                ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
                ["resource"] = Resource,
                ["state"] = state,
                ["nonce"] = nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = challenge
            };
            if (existing != null && !(existing.Scope ?? "").Split(' ').Contains("chatgpt.tokens.use.direct"))
                values["prompt"] = "consent";
            Process.Start(new ProcessStartInfo("https://auth.openai.com/api/accounts/authorize?" + Query(values)) { UseShellExecute = true });
            HttpListenerContext context;
            while (true)
            {
                context = await listener.GetContextAsync().WaitAsync(ct);
                if (context.Request.Url.AbsolutePath == "/auth/callback") break;
                context.Response.StatusCode = 404;
                context.Response.Close();
            }
            var q = context.Request.QueryString;
            byte[] page = Encoding.UTF8.GetBytes("Sign-in received. You may close this window and return to MultiTerminal.");
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.OutputStream.WriteAsync(page, ct);
            context.Response.Close();
            if (q["state"] != state) throw new InvalidOperationException("OAuth state mismatch.");
            if (!string.IsNullOrEmpty(q["error"])) throw new InvalidOperationException("ChatGPT authorization was declined or failed: " + q["error"]);
            string client = q["client_id"] ?? existing?.ClientId;
            if (string.IsNullOrEmpty(client) || client == "dynamic_agent_client" || (existing != null && client != existing.ClientId) || string.IsNullOrEmpty(q["code"])) throw new InvalidOperationException("Incomplete or mismatched OAuth registration.");
            using var result = await TokenAsync(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = client,
                ["code"] = q["code"],
                ["code_verifier"] = verifier,
                ["redirect_uri"] = redirect,
                ["resource"] = Resource
            }, ct);
            var t = result.RootElement;
            var identity = await ValidateAsync(Text(t, "id_token"), client, nonce, ct);
            if (existing != null && existing.Subject != identity.Subject) throw new InvalidOperationException("The selected account does not match the signed-in account.");
            string scope = Text(t, "scope") ?? "";
            string access = Text(t, "access_token"), refresh = Text(t, "refresh_token");
            if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh)) throw new InvalidOperationException("Token response incomplete.");
            Save(new Credential
            {
                ClientId = client, Subject = identity.Subject, Email = identity.Email,
                IdToken = Text(t, "id_token"), AccessToken = access, RefreshToken = refresh,
                Scope = scope, ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(t.GetProperty("expires_in").GetInt32())
            });
            if (!scope.Split(' ').Contains("chatgpt.tokens.use.direct"))
                throw new InvalidOperationException("ChatGPT plan use was not authorized. Sign in again to enable it.");
        }
        public bool IsSignedIn
        {
            get
            {
                var credential = Load();
                return credential != null && (credential.Scope ?? "").Split(' ').Contains("chatgpt.tokens.use.direct");
            }
        }
        public async Task<string> GetAccessTokenAsync(CancellationToken ct = default)
        {
            Directory.CreateDirectory(_directory);
            // The exclusive file lock serializes rotating refresh tokens across app processes.
            FileStream gate = null;
            while (gate == null)
            {
                ct.ThrowIfCancellationRequested();
                try { gate = new FileStream(Path.Combine(_directory, "refresh.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException) { await Task.Delay(100, ct); }
            }
            using (gate)
            {
                var c = Load() ?? throw new InvalidOperationException("Continue with ChatGPT to sign in first.");
                if (!(c.Scope ?? "").Split(' ').Contains("chatgpt.tokens.use.direct"))
                    throw new InvalidOperationException("ChatGPT plan use was not authorized. Sign in again to enable it.");
                if (c.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return c.AccessToken;
                ct.ThrowIfCancellationRequested();
                // Once sent, finish the rotation and persist its replacement even if the caller cancels.
                using var result = await TokenAsync(new Dictionary<string, string>
                {
                    ["grant_type"] = "refresh_token",
                    ["client_id"] = c.ClientId,
                    ["refresh_token"] = c.RefreshToken,
                    ["resource"] = Resource
                }, CancellationToken.None);
                var t = result.RootElement;
                string access = Text(t, "access_token"), refresh = Text(t, "refresh_token");
                if (string.IsNullOrEmpty(access) || string.IsNullOrEmpty(refresh)) throw new InvalidOperationException("Refresh response incomplete; sign in again.");
                string scope = Text(t, "scope") ?? c.Scope;
                c.AccessToken = access;
                c.RefreshToken = refresh;
                c.Scope = scope;
                c.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(t.GetProperty("expires_in").GetInt32());
                Save(c);
                if (!scope.Split(' ').Contains("chatgpt.tokens.use.direct"))
                    throw new InvalidOperationException("ChatGPT plan permission is no longer available.");
                ct.ThrowIfCancellationRequested();
                return access;
            }
        }
        public async Task<List<(string Slug, string Name)>> GetModelsAsync(CancellationToken ct = default)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Resource + "/models");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetAccessTokenAsync(ct));
            using var response = await Http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return json.RootElement.GetProperty("models").EnumerateArray().Where(m => Text(m, "visibility") == "list" && !string.IsNullOrEmpty(Text(m, "slug"))).Select(m => (Text(m, "slug"), Text(m, "display_name") ?? Text(m, "slug"))).ToList();
        }
    }
}
