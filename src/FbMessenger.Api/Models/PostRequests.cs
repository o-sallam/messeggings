namespace FbMessenger.Api.Models;

public class ScanPostsRequest
{
    /// <summary>The page's numeric ID. Optional: Facebook:DefaultPageId is used when empty.</summary>
    public string PageId { get; set; } = string.Empty;

    /// <summary>How many of the latest posts to read (1-50).</summary>
    public int MaxPosts { get; set; } = 10;

    /// <summary>Also open each post and read its comments (their authors become allowed message recipients).</summary>
    public bool IncludeComments { get; set; }

    /// <summary>With includeComments: stop after this many comments per post (1-3000).</summary>
    public int MaxCommentsPerPost { get; set; } = 50;

    /// <summary>With includeComments: also open collapsed reply threads.</summary>
    public bool IncludeReplies { get; set; }

    /// <summary>
    /// Also read the page's Reels tab (default true): reels the feed did not reach are listed too, and every reel
    /// comes back as type "reel" with its videoId. Turn off for a faster read of the feed only.
    /// </summary>
    public bool IncludeReels { get; set; } = true;

    public int TimeoutSeconds { get; set; } = 60;
}
