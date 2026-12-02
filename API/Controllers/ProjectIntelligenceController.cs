// Local adaptation. Original MultiTerminal MIT license remains in LICENSE.
using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using MultiTerminal.MCPServer.Services;
using MultiTerminal.Services;

namespace MultiTerminal.API.Controllers
{
    [ApiController]
    [Route("api/project-intelligence")]
    public sealed class ProjectIntelligenceController : ControllerBase
    {
        private readonly ProjectIntelligenceService _service;

        public ProjectIntelligenceController(MessageBroker broker)
        {
            _service = new ProjectIntelligenceService(broker);
        }

        [HttpPost("query")]
        public async Task<IActionResult> Query([FromBody] ProjectIntelligenceRequest request, CancellationToken cancellationToken)
        {
            try { return Ok(await _service.QueryAsync(request, cancellationToken)); }
            catch (ArgumentException error) { return BadRequest(new { error = error.Message }); }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is JsonException || error is InvalidOperationException)
            { return Problem(detail: "Local intelligence configuration or evidence is unavailable.", statusCode: 503); }
        }

        [HttpPost("wiki")]
        public async Task<IActionResult> Wiki([FromBody] ProjectIntelligenceRequest request, CancellationToken cancellationToken)
        {
            try { return Ok(await _service.WriteWikiAsync(request, cancellationToken)); }
            catch (ArgumentException error) { return BadRequest(new { error = error.Message }); }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is JsonException || error is InvalidOperationException)
            { return Problem(detail: "Local wiki evidence is unavailable.", statusCode: 503); }
        }

        [HttpGet("wiki")]
        public IActionResult GetWiki([FromQuery] string projectId, [FromQuery] string artifactId = null)
        {
            try
            {
                if (artifactId != null) return Ok(_service.GetWiki(projectId, artifactId));
                return Ok(_service.ListWiki(projectId));
            }
            catch (ArgumentException error) { return BadRequest(new { error = error.Message }); }
            catch (FileNotFoundException) { return NotFound(new { error = "Project wiki artifact not found." }); }
            catch (Exception error) when (error is IOException || error is InvalidDataException || error is JsonException)
            { return Problem(detail: "Local wiki cache is unavailable.", statusCode: 503); }
        }
    }
}
