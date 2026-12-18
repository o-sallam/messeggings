using Microsoft.AspNetCore.Mvc;
using FbMessenger.Api.Models;
using FbMessenger.Api.Services;
using FbMessenger.Automation;

namespace FbMessenger.Api.Controllers;

/// <summary>
/// The page's posts and their comments. POST scan reads them from Facebook (in the background queue, like every
/// browser action); GET returns what was saved by earlier scans, without opening a browser.
/// pageId is optional everywhere: Facebook:DefaultPageId is used when it is empty.
/// </summary>
[ApiController]
[Route("api/[controller]")]
public class PostsController : ControllerBase
{
    private readonly JobQueue _queue;
    private readonly FacebookAutomation _automation;
    private readonly PostStore _posts;
    private readonly ILogger<PostsController> _logger;

    public PostsController(JobQueue queue, FacebookAutomation automation, PostStore posts, ILogger<PostsController> logger)
    {
        _queue = queue;
        _automation = automation;
        _posts = posts;
        _logger = logger;
    }

    /// <summary>
    /// Queues a read of the page's latest posts (as the page). With includeComments, each post's comments are read
    /// too and their authors added to the commenters list. Poll GET /api/Posts/jobs/{jobId}. Nothing is posted.
    /// </summary>
    [HttpPost("scan")]
    [ProducesResponseType(typeof(PostJobResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<PostJobResponse> Scan([FromBody] ScanPostsRequest request)
    {
        var known = new List<string>();
        try
        {
            request.PageId = _automation.ResolvePageId(request.PageId);
            if (request.KnownPostIds is { Count: > 5000 })
            {
                throw new ArgumentException($"knownPostIds: at most 5000 IDs (got {request.KnownPostIds.Count})");
            }

            foreach (var id in request.KnownPostIds ?? new List<string>())
            {
                try
                {
                    known.Add(FacebookIds.PostId(request.PageId, id));
                }
                catch (ArgumentException ex)
                {
                    throw new ArgumentException($"knownPostIds: \"{id}\": {ex.Message}");
                }
            }
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var job = _queue.Enqueue(JobKind.PostScan, request, async () =>
            await _automation.ScanPostsAsync(request.PageId, request.MaxPosts, request.IncludeComments,
                request.MaxCommentsPerPost, request.IncludeReplies, request.TimeoutSeconds, request.IncludeReels,
                known.Distinct().ToList()));
        _logger.LogInformation("Queued posts scan job {JobId} for page {PageId}", job.Id, request.PageId);

        return AcceptedAtAction(nameof(GetJob), new { jobId = job.Id }, PostJobResponse.From(job));
    }

    [HttpGet("jobs/{jobId:guid}")]
    [ProducesResponseType(typeof(PostJobResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<PostJobResponse> GetJob(Guid jobId)
    {
        var job = _queue.Find(jobId, JobKind.PostScan);
        return job is null
            ? NotFound(new { error = "Unknown job (jobs are kept in memory for 24 hours and lost on restart)" })
            : Ok(PostJobResponse.From(job));
    }

    /// <summary>The page's saved posts (from earlier scans), latest feed order first, without their comments.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(IReadOnlyList<StoredPostSummary>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public ActionResult<IReadOnlyList<StoredPostSummary>> List([FromQuery] string? pageId)
    {
        try
        {
            return Ok(_posts.List(_automation.ResolvePageId(pageId)).Select(StoredPostSummary.From).ToList());
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// One saved post with all the comments saved for it. postId may be any of its IDs (postId, storyId, videoId,
    /// pfbid, photoId).
    /// </summary>
    [HttpGet("{postId}")]
    [ProducesResponseType(typeof(StoredPost), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<StoredPost> Get(string postId, [FromQuery] string? pageId)
    {
        string page;
        try
        {
            page = _automation.ResolvePageId(pageId);
            postId = FacebookIds.PostId(page, postId);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { error = ex.Message });
        }

        var post = _posts.Find(page, postId);
        return post is null
            ? NotFound(new { error = $"Post {postId} of page {page} is not saved yet. Run POST /api/Posts/scan or POST /api/Comments/scan." })
            : Ok(post);
    }
}
