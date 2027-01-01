using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MultiTerminal.Services
{
    internal sealed record CodexCliStatus(string Kind, string BinarySetting = "", string Installed = null,
        string Latest = null, DateTimeOffset? CheckedAt = null)
    {
        internal bool Busy => Kind is "checking" or "updating";

        internal bool CanReuseRelease(string setting, DateTimeOffset now) =>
            setting == BinarySetting && Latest != null &&
            !CodexCliUpdates.CheckIsDue(CheckedAt?.ToString("O", CultureInfo.InvariantCulture), now);

        internal static CodexCliStatus FromCheck(string binarySetting, string installed, string latest, DateTimeOffset checkedAt) =>
            new(installed == null || latest == null ? "unavailable" :
                CodexCliUpdates.IsNewer(installed, latest) ? "available" : "current",
                binarySetting, installed, latest, checkedAt);

        internal object ToView()
        {
            string label = Kind switch
            {
                "checking" => "Checking…",
                "updating" => "Updating…",
                "current" => Installed,
                "available" => $"{Installed} \u2192 {Latest}",
                "unavailable" => Installed ?? "Check unavailable",
                _ => "Check for updates"
            };
            string action = Kind == "available" ? "Update now" : Busy ? label : "Check now";
            string versions = Installed == null ? "" : $"\nInstalled {Installed}";
            if (Kind == "available") versions += $"\nUpdate available {Latest}";
            else if (Kind == "current") versions += "\nUp to date";
            else if (Kind == "unavailable") versions += "\nVersion check unavailable";
            if (CheckedAt.HasValue) versions += $"\nLast checked {CheckedAt.Value.LocalDateTime:g}";
            return new { kind = Kind, label, busy = Busy, title = $"Codex CLI - {action}{versions}" };
        }
    }

    internal static class CodexCliUpdates
    {
        private const string ReleaseFeed = "https://api.github.com/repos/openai/codex/releases/latest";
        private static readonly HttpClient ReleaseClient = new(new HttpClientHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        }) { Timeout = TimeSpan.FromSeconds(6), MaxResponseContentBufferSize = 1_048_576 };

        internal static bool CheckIsDue(string lastCheck, DateTimeOffset now) =>
            !DateTimeOffset.TryParse(lastCheck, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var previous) ||
            previous > now || now - previous >= TimeSpan.FromDays(1);

        internal static string ResolveBinary(string configured)
        {
            if (!string.IsNullOrWhiteSpace(configured) && Path.IsPathFullyQualified(configured))
                return File.Exists(configured) ? configured : null;
            string name = string.IsNullOrWhiteSpace(configured) ? "codex.exe" : configured;
            if (name.Equals("codex", StringComparison.OrdinalIgnoreCase)) name += ".exe";
            if (!name.Equals("codex.exe", StringComparison.OrdinalIgnoreCase)) return null;
            return (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(entry => entry.Trim().Trim('"'))
                .Where(Path.IsPathFullyQualified)
                .Select(directory => Path.Combine(directory, name))
                .FirstOrDefault(File.Exists);
        }

        internal static async Task<string> ReadInstalledVersionAsync(string binary)
        {
            var start = CliCommand(binary, "--version");
            start.RedirectStandardOutput = true;
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
            using var process = Process.Start(start);
            if (process == null) return null;
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                return process.ExitCode == 0 ? ParseVersionOutput(await output) : null;
            }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill();
                return null;
            }
        }

        internal static string ParseVersionOutput(string output)
        {
            var match = Regex.Match(output, @"(?m)^codex-cli[ 	]+([0-9]+.[0-9]+.[0-9]+(?:-[a-zA-Z0-9.-]+)?)[ 	]*
?$");
            return match.Success ? match.Groups[1].Value : null;
        }

        internal static async Task<string> ReadLatestVersionAsync()
        {
            // This sends a public release-metadata request only, without project or account data.
            using var request = new HttpRequestMessage(HttpMethod.Get, ReleaseFeed);
            request.Headers.UserAgent.ParseAdd("MultiTerminal-Codex-UpdateCheck/1.0");
            using var response = await ReleaseClient.SendAsync(request);
            return response.IsSuccessStatusCode ? ParseStableRelease(await response.Content.ReadAsStringAsync()) : null;
        }

        internal static string ParseStableRelease(string json)
        {
            using var document = JsonDocument.Parse(json);
            var release = document.RootElement;
            if (release.ValueKind != JsonValueKind.Object ||
                !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("tag_name", out var tag) || tag.ValueKind != JsonValueKind.String) return null;
            string name = tag.GetString();
            return name.StartsWith("rust-v", StringComparison.Ordinal) &&
                Regex.IsMatch(name[6..], @"^[0-9]+.[0-9]+.[0-9]+$") ? name[6..] : null;
        }

        internal static bool IsNewer(string installed, string latest)
        {
            if (installed == null || latest == null || !Version.TryParse(latest, out var available)) return false;
            string[] parts = installed.Split('-', 2);
            return Version.TryParse(parts[0], out var current) &&
                (available > current || (available == current && parts.Length == 2));
        }

        internal static bool BinaryIsInUse(string binary)
        {
            bool inUse = false;
            foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(binary)))
            {
                using (process)
                {
                    try { inUse |= string.Equals(process.MainModule?.FileName, binary, StringComparison.OrdinalIgnoreCase); }
                    catch (Win32Exception) { inUse = true; }
                    catch (InvalidOperationException) { }
                }
            }
            return inUse;
        }

        internal static async Task<int> UpdateAsync(string binary, IProgress<string> output)
        {
            var start = CliCommand(binary, "update");
            start.RedirectStandardOutput = true;
            start.RedirectStandardError = true;
            start.RedirectStandardInput = true;
            using var process = Process.Start(start);
            if (process == null) throw new InvalidOperationException("The Codex updater did not start.");
            process.StandardInput.Close();

            // Drain both pipes concurrently so noisy installer subprocesses can keep running.
            await Task.WhenAll(ReadUpdateOutputAsync(process.StandardOutput, output, ""),
                ReadUpdateOutputAsync(process.StandardError, output, "[stderr] "), process.WaitForExitAsync());
            return process.ExitCode;
        }

        private static async Task ReadUpdateOutputAsync(StreamReader reader, IProgress<string> output, string prefix)
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
                output.Report(prefix + line);
        }

        private static ProcessStartInfo CliCommand(string binary, string argument)
        {
            var start = new ProcessStartInfo(binary)
            {
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            start.ArgumentList.Add(argument);
            return start;
        }
    }
}
