namespace FbMessenger.Api.Models;

public class ReplyToCommentRequest
{
    /// <summary>
    /// The page's numeric ID. The reply is posted as this page, on one of its own posts. Optional:
    /// Facebook:DefaultPageId is used when empty.
    /// </summary>
    public string PageId { get; set; } = string.Empty;

    /// <summary>
    /// The post: postId from GET /api/Posts, a numeric post ID, a reel/video ID, "pfbid...", the Graph API form
    /// "{pageId}_{postId}", or the post's URL.
    /// </summary>
    public string PostId { get; set; } = string.Empty;

    /// <summary>The comment's ID: numeric, or the Graph API form "{postId}_{commentId}".</summary>
    public string CommentId { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 60;
}

public class ScanCommentsRequest
{
    /// <summary>The page's numeric ID. Optional: Facebook:DefaultPageId is used when empty.</summary>
    public string PageId { get; set; } = string.Empty;

    /// <summary>Any form accepted by the reply's postId (ID from GET /api/Posts, reel/video ID, URL, ...).</summary>
    public string PostId { get; set; } = string.Empty;

    /// <summary>Stop after this many comments (1-3000). A post with hundreds of comments takes several minutes.</summary>
    public int MaxComments { get; set; } = 100;

    /// <summary>Also open collapsed reply threads, so people who only replied to a comment are found too.</summary>
    public bool IncludeReplies { get; set; }

    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>
    /// "incremental" (default): find the comments written since the last scan; with newestFirst and knownCommentIds
    /// the scan stops loading once it reaches comments the caller already has. "full": read the whole list in the
    /// "All comments" order, to the end (or maxComments / the 12-minute limit); newestFirst and knownCommentIds are
    /// ignored. Anything else is a 400.
    /// </summary>
    public string? Mode { get; set; }

    /// <summary>Incremental only: set the comments order to "Newest" («الأحدث»), on posts and in the reel viewer.</summary>
    public bool NewestFirst { get; set; }

    /// <summary>
    /// Incremental only: IDs of top-level comments the caller already has (up to 5000, any order). Once
    /// min(3, their number) of them are loaded, no more comments are loaded; only when the Newest order was really
    /// applied (else the notes say so and the scan goes on without an early stop).
    /// </summary>
    public List<string>? KnownCommentIds { get; set; }
}
