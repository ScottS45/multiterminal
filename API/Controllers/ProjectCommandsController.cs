using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;

namespace MultiTerminal.API.Controllers
{
    [ApiController]
    [Route("api/projects/{projectId}/commands")]
    [LocalProjectControl]
    public sealed class ProjectCommandsController(ProjectOpenService control) : ControllerBase
    {
        public sealed record CommandRequest(string ConversationId, string Shell, string Script);

        [HttpPost]
        [RequestSizeLimit(100000)]
        public async Task<IActionResult> Run(string projectId, CommandRequest request,
            [FromHeader(Name = "X-MultiTerminal-Launch-Nonce")] string nonce)
        {
            if (request == null || !Guid.TryParseExact(request.ConversationId, "N", out _) ||
                request.Shell is not ("cmd" or "dotnet") || string.IsNullOrWhiteSpace(request.Script) ||
                request.Script.Length > 10000 || request.Script.Contains('\0'))
                return Problem(detail: "Supply the managed conversation and a valid Windows command.", statusCode: 400);
            if (control.RunProjectCommand == null)
                return Problem(detail: "MultiTerminal is unavailable.", statusCode: 503);
            try
            {
                var result = await control.RunProjectCommand(projectId, request.ConversationId, nonce, request.Shell,
                    request.Script, HttpContext.RequestAborted);
                return result == null ? Problem(detail: "Use the owning conversation's local MCP server during its active turn.",
                    statusCode: 403) : Ok(result);
            }
            catch (InvalidOperationException error)
            {
                return Problem(detail: error.Message, statusCode: 409);
            }
            catch (OperationCanceledException)
            {
                return Problem(detail: "The isolated command was cancelled or timed out.", statusCode: 408);
            }
        }
    }
}
