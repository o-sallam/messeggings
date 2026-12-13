using Microsoft.AspNetCore.Mvc;
using FbMessenger.Api.Models;
using FbMessenger.Api.Services;
using FbMessenger.Automation;

namespace FbMessenger.Api.Controllers;

/// <summary>
/// Public replies to comments on the page's posts, and the list of people who commented. Replies and scans run in
/// the same background queue as messages (one browser action at a time); replies also share the pacing and the
/// daily cap. Only someone in the commenters list can be sent a private message.
/// pageId is optional everywhere: Facebook:DefaultPageId is used when it is empty.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class CommentsController : ControllerBase
{
    private readonly JobQueue _queue;
    private readonly FacebookAutomation _automation;
    private readonly CommenterRegistry _commenters;
    private readonly ILogger<CommentsController> _logger;

    public CommentsController(
        JobQueue queue, FacebookAutomation automation, CommenterRegistry commenters, ILogger<CommentsController> logger)
    {
        _queue = queue;
        _automation = automation;
        _commenters = commenters;
        _logger = logger;
    }

    /// <summary>
    /// Queues a public reply, as the page, to a comment on one of the page's posts. Returns at once with a job ID;
    /// poll GET /api/Comments/jobs/{jobId}. When done, the job names the commenter, who is now allowed a private message.
    /// </summary>
    [HttpPost("reply")]
    [ProducesResponseType(typeof(CommentJobResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<CommentJobResponse> Reply([FromBody] ReplyToCommentRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Message))
        {
            return BadRequest(new { error = "message is required" });
        }

        try
        {
            request.PageId = _automation.ResolvePageId(request.PageId);
            request.PostId = FacebookIds.PostId(request.PageId, request.PostId);
            request.CommentId = FacebookIds.CommentId(request.CommentId);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var job = _queue.Enqueue(JobKind.CommentReply, request, async () =>
            await _automation.ReplyToCommentAsync(
                request.PageId, request.PostId, request.CommentId, request.Message, request.TimeoutSeconds));
        _logger.LogInformation("Queued comment reply job {JobId} for comment {CommentId}", job.Id, request.CommentId);

        return AcceptedAtAction(nameof(GetJob), new { jobId = job.Id }, CommentJobResponse.From(job));
    }

    /// <summary>
    /// Queues a read of a post's comments. When done, the job lists the comments (ID, author, text), and every
    /// author is added to the commenters list. Nothing is posted, so it does not count against the daily cap.
    /// </summary>
    [HttpPost("scan")]
    [ProducesResponseType(typeof(CommentJobResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<CommentJobResponse> Scan([FromBody] ScanCommentsRequest request)
    {
        try
        {
            request.PageId = _automation.ResolvePageId(request.PageId);
            request.PostId = FacebookIds.PostId(request.PageId, request.PostId);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var job = _queue.Enqueue(JobKind.CommentScan, request, async () =>
            await _automation.ScanCommentsAsync(
                request.PageId, request.PostId, request.MaxComments, request.IncludeReplies, request.TimeoutSeconds));
        _logger.LogInformation("Queued comment scan job {JobId} for post {PostId}", job.Id, request.PostId);

        return AcceptedAtAction(nameof(GetJob), new { jobId = job.Id }, CommentJobResponse.From(job));
    }

    [HttpGet("jobs/{jobId:guid}")]
    [ProducesResponseType(typeof(CommentJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<CommentJobResponse> GetJob(Guid jobId)
    {
        var job = _queue.Find(jobId, JobKind.CommentReply, JobKind.CommentScan);
        return job is null
            ? NotFound(new { error = "Unknown job (jobs are kept in memory for 24 hours and lost on restart)" })
            : Ok(CommentJobResponse.From(job));
    }

    /// <summary>People seen commenting on the page's posts, newest first. These are the only allowed message recipients.</summary>
    [HttpGet("commenters")]
    [ProducesResponseType(typeof(IReadOnlyList<Commenter>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<IReadOnlyList<Commenter>> Commenters([FromQuery] string? pageId)
    {
        try
        {
            return Ok(_commenters.List(_automation.ResolvePageId(pageId)));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Whether a private message to this person is allowed: 200 with their entry when they commented on a post of
    /// the page, 404 when not. recipientId is a numeric user ID or a username.
    /// </summary>
    [HttpGet("commenters/{recipientId}")]
    [ProducesResponseType(typeof(Commenter), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<Commenter> Commenter(string recipientId, [FromQuery] string? pageId)
    {
        string page;
        try
        {
            page = _automation.ResolvePageId(pageId);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var entry = _commenters.Find(page, recipientId);
        return entry is null
            ? NotFound(new { error = $"{recipientId} has not commented on a post of page {page} (as far as this service knows)" })
            : Ok(entry);
    }
}
