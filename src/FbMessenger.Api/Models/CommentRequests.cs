namespace FbMessenger.Api.Models;

public class ReplyToCommentRequest
{
    /// <summary>The page's numeric ID. The reply is posted as this page, on one of its own posts.</summary>
    public string PageId { get; set; } = string.Empty;

    /// <summary>The post's ID: numeric, "pfbid...", or the Graph API form "{pageId}_{postId}".</summary>
    public string PostId { get; set; } = string.Empty;

    /// <summary>The comment's ID: numeric, or the Graph API form "{postId}_{commentId}".</summary>
    public string CommentId { get; set; } = string.Empty;

    public string Message { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 60;
}

public class ScanCommentsRequest
{
    public string PageId { get; set; } = string.Empty;
    public string PostId { get; set; } = string.Empty;

    /// <summary>Stop after this many comments (1-500).</summary>
    public int MaxComments { get; set; } = 100;

    /// <summary>Also open collapsed reply threads, so people who only replied to a comment are found too.</summary>
    public bool IncludeReplies { get; set; }

    public int TimeoutSeconds { get; set; } = 60;
}
