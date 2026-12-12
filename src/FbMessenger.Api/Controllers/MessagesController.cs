using Microsoft.AspNetCore.Mvc;
using FbMessenger.Api.Models;
using FbMessenger.Api.Services;

namespace FbMessenger.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MessagesController : ControllerBase
{
    private readonly MessageQueue _queue;
    private readonly ILogger<MessagesController> _logger;

    public MessagesController(MessageQueue queue, ILogger<MessagesController> logger)
    {
        _queue = queue;
        _logger = logger;
    }

    /// <summary>
    /// Queues a message and returns at once with a job ID. Poll GET /api/Messages/jobs/{jobId} for the result:
    /// sends are paced, so one can take a few minutes.
    /// </summary>
    [HttpPost("send")]
    [ProducesResponseType(typeof(MessageJobResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<MessageJobResponse> Send([FromBody] SendMessageRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RecipientId))
        {
            return BadRequest(new { error = "recipientId is required" });
        }

        if (string.IsNullOrWhiteSpace(request.Message))
        {
            return BadRequest(new { error = "message is required" });
        }

        var job = _queue.Enqueue(request);
        _logger.LogInformation("Queued job {JobId} for {RecipientId}", job.Id, request.RecipientId);

        return AcceptedAtAction(nameof(GetJob), new { jobId = job.Id }, MessageJobResponse.From(job));
    }

    [HttpGet("jobs/{jobId:guid}")]
    [ProducesResponseType(typeof(MessageJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<MessageJobResponse> GetJob(Guid jobId)
    {
        var job = _queue.Find(jobId);
        return job is null
            ? NotFound(new { error = "Unknown job (jobs are kept in memory for 24 hours and lost on restart)" })
            : Ok(MessageJobResponse.From(job));
    }

    [HttpGet("health")]
    public IActionResult Health()
    {
        return Ok(new { status = "healthy", timestamp = DateTime.UtcNow });
    }
}
