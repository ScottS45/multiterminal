using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using MultiTerminal.Conversation;
using MultiTerminal.MCPServer.Services;

namespace MultiTerminal.API.Controllers
{
    /// <summary>
    /// <c>POST /api/projects/{projectId}/open</c>: bring the project's PM pane to the front, or launch the
    /// project where the Owner left off (its launch mode decides new / continue / ask) when no pane has it
    /// open. For MT Conductor (ClarionLive#83). No request body.
    /// <para>
    /// Its own controller, not part of <see cref="ProjectContextController"/>, on purpose: that controller
    /// is also mounted on the phone gateway (<c>GatewayControllerFeatureProvider</c>), and raising or
    /// launching windows on the desk is not something the phone should do through a side door.
    /// </para>
    /// <para>
    /// Responses: 200 <c>{result:"focused", projectId, projectName, paneTitle, floating, otherPanes}</c>;
    /// 200 <c>{result:"opened", projectId, projectName}</c> if the pane was attached immediately;
    /// 202 <c>{result:"launching", projectId, projectName}</c> while the saved-conversation chooser is pending;
    /// 404 unknown project; 503 when MT's window is not ready or the open failed.
    /// </para>
    /// <para>
    /// Windows only lets the foreground process hand focus to another one. A caller that wants MT to come
    /// to the front should call <c>AllowSetForegroundWindow</c> with MT's pid (from <c>GET /api/health</c>)
    /// before posting; otherwise MT may only flash in the taskbar.
    /// </para>
    /// </summary>
    [ApiController]
    [Route("api/projects")]
    [LocalProjectControl]
    public class ProjectOpenController : ControllerBase
    {
        private readonly ProjectOpenService _openService;

        public ProjectOpenController(ProjectOpenService openService)
        {
            _openService = openService;
        }

        [HttpPost("{projectId}/open")]
        public async Task<IActionResult> Open(string projectId)
        {
            var outcome = await _openService.OpenAsync(projectId).ConfigureAwait(false);
            return ToResponse(outcome);
        }

        /// <summary>
        /// <c>GET /api/projects/open-state</c>: the projects open in a PM pane right now, by the same rule the
        /// "already open" question and <see cref="Open"/> use. A project not listed has no pane open.
        /// 200 <c>{projects:[{projectId, openPanes}]}</c>; 503 when MT's window is not ready.
        /// </summary>
        [HttpGet("open-state")]
        public async Task<IActionResult> OpenState()
        {
            var state = await _openService.GetOpenStateAsync().ConfigureAwait(false);
            return ToOpenStateResponse(state);
        }

        [HttpPost("{projectId}/conversations/{conversationId}/activate")]
        public async Task<IActionResult> ActivateConversation(string projectId, string conversationId, [FromQuery] string helperId = null)
        {
            var activate = _openService.OnActivateRequested;
            if (activate == null) return Problem(detail: "MultiTerminal's window is not ready yet.", statusCode: 503);
            return ConversationResponse(await activate(projectId, conversationId, helperId).ConfigureAwait(false));
        }

        public sealed record ExternalMessage(string Text);

        [HttpPost("{projectId}/delegations")]
        [RequestSizeLimit(4096)]
        public async Task<IActionResult> Delegate(string projectId, ManagedDelegationRequest request,
            [FromHeader(Name = "X-MultiTerminal-Launch-Nonce")] string nonce)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.TaskId) || string.IsNullOrWhiteSpace(request.ProfileId))
                return Problem(detail: "Supply a Task Board card and target profile.", statusCode: 400);
            var dispatch = _openService.OnDelegateRequested;
            return dispatch == null ? Problem(detail: "MultiTerminal's window is not ready.", statusCode: 503)
                : DelegationResponse(await dispatch(projectId, request, nonce).ConfigureAwait(false));
        }

        [HttpGet("{projectId}/delegations/{conversationId}")]
        public async Task<IActionResult> DelegationStatus(string projectId, string conversationId, [FromQuery] string parentConversationId,
            [FromHeader(Name = "X-MultiTerminal-Launch-Nonce")] string nonce)
        {
            var read = _openService.OnDelegationStatusRequested;
            return read == null ? Problem(detail: "MultiTerminal's window is not ready.", statusCode: 503)
                : DelegationResponse(await read(projectId, parentConversationId, conversationId, nonce).ConfigureAwait(false));
        }

        /// <summary>
        /// Enumerates at most 100 child session identity records for one nonce-authenticated parent in this project.
        /// It does not return helper output or provider usage values.
        /// </summary>
        [HttpGet("{projectId}/delegations")]
        public async Task<IActionResult> ManagedUsage(string projectId, [FromQuery] string parentConversationId,
            [FromQuery] int limit = 100, [FromHeader(Name = "X-MultiTerminal-Launch-Nonce")] string nonce = null)
        {
            if (string.IsNullOrWhiteSpace(projectId) || !Guid.TryParseExact(parentConversationId, "N", out _))
                return Problem(detail: "Supply a project and an exact parent conversation ID.", statusCode: 400);
            if (string.IsNullOrWhiteSpace(nonce))
                return Problem(detail: "The parent launch nonce is required.", statusCode: 403);
            if (limit is < 1 or > 100)
                return Problem(detail: "The enumeration limit must be between 1 and 100.", statusCode: 400);

            var enumerate = _openService.OnManagedUsageRequested;
            if (enumerate == null) return Problem(detail: "MultiTerminal's window is not ready.", statusCode: 503);
            var result = await enumerate(projectId, parentConversationId, nonce, limit).ConfigureAwait(false);
            return result == null ? Problem(detail: "MultiTerminal's window did not respond.", statusCode: 503)
                : result.Error == null ? StatusCode(result.Status, result)
                : Problem(detail: result.Error, statusCode: result.Status);
        }

        private IActionResult DelegationResponse(ManagedDelegationResult result) => result.Error == null
            ? StatusCode(result.Status, result) : Problem(detail: result.Error, statusCode: result.Status);

        [HttpPost("{projectId}/delegations/{conversationId}/handled")]
        public async Task<IActionResult> DelegationHandled(string projectId, string conversationId, [FromQuery] string parentConversationId,
            [FromHeader(Name = "X-MultiTerminal-Launch-Nonce")] string nonce)
        {
            var handle = _openService.OnDelegationHandled;
            return handle == null ? Problem(detail: "MultiTerminal's window is not ready.", statusCode: 503)
                : DelegationResponse(await handle(projectId, parentConversationId, conversationId, nonce).ConfigureAwait(false));
        }

        [HttpPost("{projectId}/conversations/{conversationId}/messages")]
        [RequestSizeLimit(32768)]
        public async Task<IActionResult> SendMessage(string projectId, string conversationId, ExternalMessage message)
        {
            if (string.IsNullOrWhiteSpace(message?.Text) || message.Text.Length > 2000 || message.Text.Any(c => char.IsControl(c) && c != '\r' && c != '\n' && c != '\t'))
                return Problem(detail: "Provide a message of 1–2,000 characters.", statusCode: 400);

            var send = _openService.OnSendRequested;
            if (send == null) return Problem(detail: "MultiTerminal's window is not ready yet.", statusCode: 503);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            deadline.CancelAfter(TimeSpan.FromSeconds(60));
            var outcome = await send(projectId, conversationId, message.Text, deadline.Token).ConfigureAwait(false);
            return ConversationResponse(outcome);
        }

        private IActionResult ConversationResponse(ExternalConversationResult outcome)
            => StatusCode(outcome.Status, new { result = outcome.Result, turnId = outcome.TurnId, error = outcome.Error });

        /// <summary>The HTTP form of an open-state answer. Internal for the tests.</summary>
        internal IActionResult ToOpenStateResponse(System.Collections.Generic.IReadOnlyList<ProjectOpenState> state)
        {
            if (state == null)
                return Problem(detail: "MultiTerminal's window is not ready yet.", statusCode: 503);
            return Ok(new
            {
                projects = state.Select(s => new
                {
                    projectId = s.ProjectId, openPanes = s.OpenPanes, name = s.Details?.Name,
                    active = s.Details?.Active ?? false, opening = s.Details?.Opening ?? false,
                    conversations = s.Details?.Conversations ?? Array.Empty<OpenConversationPane>()
                }).ToList(),
            });
        }

        /// <summary>The HTTP form of an outcome. Internal so the tests can map each outcome without a host.</summary>
        internal IActionResult ToResponse(ProjectOpenOutcome outcome)
        {
            switch (outcome.Result)
            {
                case ProjectOpenResult.Focused:
                    return Ok(new
                    {
                        result = "focused",
                        projectId = outcome.ProjectId,
                        projectName = outcome.ProjectName,
                        paneTitle = outcome.PaneTitle,
                        floating = outcome.Floating,
                        otherPanes = outcome.OtherPanes,
                    });
                case ProjectOpenResult.Launching:
                    return StatusCode(202, new
                    {
                        result = "launching",
                        projectId = outcome.ProjectId,
                        projectName = outcome.ProjectName,
                    });
                case ProjectOpenResult.Opened:
                    return Ok(new { result = "opened", projectId = outcome.ProjectId, projectName = outcome.ProjectName });
                case ProjectOpenResult.NotFound:
                    return Problem(detail: outcome.Error ?? $"Project '{outcome.ProjectId}' not found", statusCode: 404);
                default:
                    return Problem(detail: outcome.Error ?? "Open failed", statusCode: 503);
            }
        }
    }

    /// <summary>Use the existing loopback listener and exclude browser and forwarded requests from desktop control.</summary>
    internal sealed class LocalProjectControlAttribute : Attribute, IAuthorizationFilter
    {
        public void OnAuthorization(AuthorizationFilterContext context)
        {
            var request = context.HttpContext.Request;
            var remote = context.HttpContext.Connection.RemoteIpAddress;
            string host = request.Host.Host;
            if (remote == null || !IPAddress.IsLoopback(remote) ||
                !(host == "127.0.0.1" || string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) ||
                request.Headers.ContainsKey("Origin") || request.Headers.ContainsKey("Sec-Fetch-Site") ||
                request.Headers.ContainsKey("Forwarded") || request.Headers.Keys.Any(key => key.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)))
            {
                context.Result = new StatusCodeResult(403);
            }
        }
    }
}
