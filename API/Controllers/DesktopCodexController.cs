using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;

namespace MultiTerminal.API.Controllers
{
    [ApiController]
    [Route("api/projects/{projectId}/desktop-codex")]
    [LocalProjectControl]
    public sealed class DesktopCodexController(ProjectOpenService control) : ControllerBase
    {
        public sealed record Command(string Action, string ConversationId, string TurnId, string Text, string Agent, string Cursor,
            string Model = null, string ReasoningEffort = null);

        [HttpPost]
        [RequestSizeLimit(32768)]
        public async Task<IActionResult> Run(string projectId, Command command,
            [FromHeader(Name = "X-MultiTerminal-Desktop-Key")] string key)
        {
            if (!AllowsProject(projectId, key)) return StatusCode(403);
            if (command?.Action is not ("models" or "list" or "read" or "send" or "steer" or "start" or "cancel") ||
                (command.Action is not ("models" or "list" or "start") && !Guid.TryParseExact(command.ConversationId, "N", out _)) ||
                (command.Action is "steer" or "cancel" && !Guid.TryParse(command.TurnId, out _)) ||
                (command.Action is "send" or "steer" or "start" && (string.IsNullOrWhiteSpace(command.Text) ||
                    command.Text.Length > 4000 || command.Text.Any(c => char.IsControl(c) && c != '\r' && c != '\n' && c != '\t'))) ||
                (command.Cursor != null && (!int.TryParse(command.Cursor, out int cursor) || cursor < 0)) ||
                command.Agent?.Length > 128 ||
                !ValidSetting(command.Model, 128) || !ValidSetting(command.ReasoningEffort, 32) ||
                (command.Action is not ("start" or "send") && (command.Model != null || command.ReasoningEffort != null)))
                return Problem(detail: "Supply a valid action, target and instruction.", statusCode: 400);

            var run = control.OnDesktopCodexRequested;
            if (run == null) return Problem(detail: "MultiTerminal is still starting.", statusCode: 503);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            try
            {
                var result = await run(projectId, command, deadline.Token).WaitAsync(deadline.Token);
                return StatusCode(result.Status, result.Body);
            }
            catch (OperationCanceledException)
            {
                return Problem(detail: "Request expired. Read the conversation before retrying a write.", statusCode: 504);
            }
        }

        private static bool ValidSetting(string value, int maximum) =>
            value == null || (value.Length > 0 && value.Length <= maximum && value.All(c => !char.IsWhiteSpace(c) && !char.IsControl(c)));

        // This opt-in is read on every request so removing a project or rotating the key revokes access immediately.
        private static bool AllowsProject(string id, string key)
        {
            if (key?.Length != 64 || !key.All(Uri.IsHexDigit)) return false;
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".agents", "local-codex-control.json");
            try
            {
                using var config = JsonDocument.Parse(System.IO.File.ReadAllText(path));
                string expected = config.RootElement.GetProperty("multiTerminalKey").GetString();
                return expected?.Length == 64 && expected.All(Uri.IsHexDigit) &&
                    CryptographicOperations.FixedTimeEquals(Convert.FromHexString(key), Convert.FromHexString(expected)) &&
                    config.RootElement.GetProperty("projects").EnumerateArray().Any(project =>
                        project.GetProperty("id").GetString() == id &&
                        project.TryGetProperty("managed", out var enabled) && enabled.ValueKind == JsonValueKind.True);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
            {
                return false;
            }
        }
    }
}
