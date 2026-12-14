using Microsoft.AspNetCore.Mvc;
using FbMessenger.Api.Models;
using FbMessenger.Api.Services;
using FbMessenger.Automation;

namespace FbMessenger.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
public class MessagesController : ControllerBase
{
    private readonly JobQueue _queue;
    private readonly FacebookAutomation _automation;
    private readonly StateStorage _storage;
    private readonly ILogger<MessagesController> _logger;

    public MessagesController(
        JobQueue queue, FacebookAutomation automation, StateStorage storage, ILogger<MessagesController> logger)
    {
        _queue = queue;
        _automation = automation;
        _storage = storage;
        _logger = logger;
    }

    /// <summary>
    /// Queues a private message and returns at once with a job ID. Poll GET /api/Messages/jobs/{jobId} for the
    /// result: sends are paced, so one can take a few minutes. With Facebook:Messaging:OnlyToCommenters on (the
    /// default), the recipient must have commented on a post of the page (see /api/Comments), or the call returns 403.
    /// </summary>
    [HttpPost("send")]
    [ProducesResponseType(typeof(MessageJobResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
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

        // No pageId: the default page (Facebook:DefaultPageId) if one is set, else the personal account.
        request.PageId = string.IsNullOrWhiteSpace(request.PageId) ? _automation.DefaultPageId ?? string.Empty : request.PageId.Trim();
        request.RecipientId = request.RecipientId.Trim();

        try
        {
            _automation.EnsureRecipientAllowed(request.PageId, request.RecipientId);
        }
        catch (MessagingPolicyException ex)
        {
            _logger.LogWarning("Refused message to {RecipientId}: {Reason}", request.RecipientId, ex.Message);
            return StatusCode(StatusCodes.Status403Forbidden, new { error = ex.Message });
        }

        var job = _queue.Enqueue(JobKind.Message, request, async () =>
        {
            await _automation.SendMessageAsync(
                request.PageId, request.RecipientId, request.Message, request.TimeoutSeconds);
            return null;
        });
        _logger.LogInformation("Queued message job {JobId} for {RecipientId}", job.Id, request.RecipientId);

        return AcceptedAtAction(nameof(GetJob), new { jobId = job.Id }, MessageJobResponse.From(job));
    }

    [HttpGet("jobs/{jobId:guid}")]
    [ProducesResponseType(typeof(MessageJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<MessageJobResponse> GetJob(Guid jobId)
    {
        var job = _queue.Find(jobId, JobKind.Message);
        return job is null
            ? NotFound(new { error = "Unknown job (jobs are kept in memory for 24 hours and lost on restart)" })
            : Ok(MessageJobResponse.From(job));
    }

    /// <summary>
    /// 200 when the service can work; 503 when its storage cannot be used (PostgreSQL configured or required but not
    /// reachable, or DATABASE_URL / Facebook__SessionKey missing or invalid). Railway's deploy health check uses this,
    /// so a new version that cannot reach its database never replaces the running one. Says nothing about the
    /// Facebook login (see GET /api/session/check).
    /// </summary>
    [HttpGet("health")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status503ServiceUnavailable)]
    public async Task<IActionResult> Health(CancellationToken token)
    {
        var ok = await _storage.CheckAsync(token);
        var body = new { status = ok ? "healthy" : "unhealthy", timestamp = DateTime.UtcNow, storage = _storage.Status.ToView() };
        return ok ? Ok(body) : StatusCode(StatusCodes.Status503ServiceUnavailable, body);
    }
}
