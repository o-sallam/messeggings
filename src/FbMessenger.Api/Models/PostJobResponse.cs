using FbMessenger.Api.Services;
using FbMessenger.Automation;

namespace FbMessenger.Api.Models;

/// <summary>A post read from the page's feed, with its comments when the scan read them.</summary>
public class PostView
{
    /// <summary>Pass this as postId to /api/Comments/scan and /api/Comments/reply.</summary>
    public string PostId { get; set; } = string.Empty;

    /// <summary>The post's own numeric ID, when known (comment IDs refer to it).</summary>
    public string? StoryId { get; set; }

    public string? VideoId { get; set; }
    public string? Pfbid { get; set; }
    public string? PhotoId { get; set; }

    /// <summary>reel, video, photo or post.</summary>
    public string Type { get; set; } = string.Empty;

    public string? Url { get; set; }
    public string? Text { get; set; }

    /// <summary>As Facebook shows it: "3h", "2d", or a date.</summary>
    public string? Age { get; set; }

    /// <summary>When the post was published, if Facebook's data said (e.g. reels from the Reels tab).</summary>
    public DateTime? CreatedAtUtc { get; set; }

    /// <summary>With includeComments: the comments read (null when not read).</summary>
    public IReadOnlyList<ScannedComment>? Comments { get; set; }

    /// <summary>With includeComments: why no comments were read, if so.</summary>
    public string? CommentsError { get; set; }

    public static PostView From(PostScanItem item) => new()
    {
        PostId = item.Post.PostId,
        StoryId = item.Post.StoryId,
        VideoId = item.Post.VideoId,
        Pfbid = item.Post.Pfbid,
        PhotoId = item.Post.PhotoId,
        Type = item.Post.Type,
        Url = item.Post.Url,
        Text = item.Post.Text,
        Age = item.Post.Age,
        CreatedAtUtc = item.Post.CreatedUtc,
        Comments = item.Comments,
        CommentsError = item.CommentsError
    };
}

public class PostJobResponse
{
    public Guid JobId { get; set; }
    public CommentJobStatus Status { get; set; }
    public string? ErrorMessage { get; set; }
    public string PageId { get; set; } = string.Empty;

    /// <summary>When done: the posts, newest first (a pinned post may come first).</summary>
    public IReadOnlyList<PostView>? Posts { get; set; }

    /// <summary>When done: where the feed was read, and what was tried (for diagnosing an empty result).</summary>
    public string? PageUrl { get; set; }
    public IReadOnlyList<string>? Notes { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public static PostJobResponse From(AutomationJob job)
    {
        var response = new PostJobResponse
        {
            JobId = job.Id,
            Status = CommentJobResponse.StatusOf(job.State),
            ErrorMessage = job.Error,
            PageId = (job.Request as ScanPostsRequest)?.PageId ?? string.Empty,
            CreatedAtUtc = job.CreatedAtUtc,
            CompletedAtUtc = job.CompletedAtUtc
        };

        if (job.Result is PostScanResult result)
        {
            response.Posts = result.Posts.Select(PostView.From).ToList();
            response.PageUrl = result.PageUrl;
            response.Notes = result.Notes;
        }

        return response;
    }
}

/// <summary>A saved post without its comments (GET /api/Posts).</summary>
public class StoredPostSummary
{
    public string PostId { get; set; } = string.Empty;
    public string? StoryId { get; set; }
    public string? VideoId { get; set; }
    public string? Pfbid { get; set; }
    public string? PhotoId { get; set; }
    public string? Type { get; set; }
    public string? Url { get; set; }
    public string? Text { get; set; }

    /// <summary>As Facebook showed it at the last posts scan ("3h", "2d", a date).</summary>
    public string? Age { get; set; }

    /// <summary>When the post was published, if Facebook's data said.</summary>
    public DateTime? CreatedAtUtc { get; set; }

    public int? FeedPosition { get; set; }
    public DateTime FirstSeenUtc { get; set; }
    public DateTime LastSeenUtc { get; set; }
    public DateTime? CommentsScannedUtc { get; set; }

    /// <summary>Comments saved for this post (read so far; the post may have more).</summary>
    public int CommentCount { get; set; }

    public static StoredPostSummary From(StoredPost post) => new()
    {
        PostId = post.PostId,
        StoryId = post.StoryId,
        VideoId = post.VideoId,
        Pfbid = post.Pfbid,
        PhotoId = post.PhotoId,
        Type = post.Type,
        Url = post.Url,
        Text = post.Text,
        Age = post.Age,
        CreatedAtUtc = post.CreatedUtc,
        FeedPosition = post.FeedPosition,
        FirstSeenUtc = post.FirstSeenUtc,
        LastSeenUtc = post.LastSeenUtc,
        CommentsScannedUtc = post.CommentsScannedUtc,
        CommentCount = post.Comments.Count
    };
}
