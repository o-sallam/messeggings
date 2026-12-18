using FbMessenger.Api.Services;
using FbMessenger.Automation;

namespace FbMessenger.Api.Models;

public enum CommentJobType { Reply, Scan }

public enum CommentJobStatus { Queued, Running, Done, Failed }

public class CommentJobResponse
{
    public Guid JobId { get; set; }
    public CommentJobType Type { get; set; }
    public CommentJobStatus Status { get; set; }
    public string? ErrorMessage { get; set; }
    public string PageId { get; set; } = string.Empty;
    public string PostId { get; set; } = string.Empty;

    /// <summary>Reply jobs: the comment replied to.</summary>
    public string? CommentId { get; set; }

    /// <summary>Reply jobs, when done: who wrote the comment. Use its userId as recipientId for a private message.</summary>
    public CommentAuthor? Commenter { get; set; }

    /// <summary>Reply jobs, when done: the comment's text as shown on Facebook.</summary>
    public string? CommentText { get; set; }

    /// <summary>Scan jobs, when done: the comments read from the post.</summary>
    public IReadOnlyList<ScannedComment>? Comments { get; set; }

    /// <summary>Scan jobs, when done: the post's own numeric ID, when its comments revealed it (e.g. for a reel ID).</summary>
    public string? StoryId { get; set; }

    /// <summary>Scan jobs, when done: where the browser read the comments, and what it tried (to diagnose an empty scan).</summary>
    public string? PageUrl { get; set; }
    public IReadOnlyList<string>? Notes { get; set; }

    /// <summary>Scan jobs: "incremental" or "full".</summary>
    public string? Mode { get; set; }

    /// <summary>Scan jobs: comments loaded so far (updated while the job runs; final when it is done).</summary>
    public int? LoadedCount { get; set; }

    /// <summary>Scan jobs: the post's comment count as Facebook shows it (replies included); null when not exact or not shown.</summary>
    public int? ExpectedCount { get; set; }

    /// <summary>
    /// Full scans, when done: true when the end of the comments was reached; false when stopped by maxComments, the
    /// time limit or a stalled load. Null for incremental scans and while running.
    /// </summary>
    public bool? Complete { get; set; }

    public DateTime CreatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public static CommentJobResponse From(AutomationJob job)
    {
        var response = new CommentJobResponse
        {
            JobId = job.Id,
            Status = StatusOf(job.State),
            ErrorMessage = job.Error,
            CreatedAtUtc = job.CreatedAtUtc,
            CompletedAtUtc = job.CompletedAtUtc
        };

        switch (job.Request)
        {
            case ReplyToCommentRequest reply:
                response.Type = CommentJobType.Reply;
                response.PageId = reply.PageId;
                response.PostId = reply.PostId;
                response.CommentId = reply.CommentId;
                break;
            case ScanCommentsRequest scan:
                response.Type = CommentJobType.Scan;
                response.PageId = scan.PageId;
                response.PostId = scan.PostId;
                response.Mode = scan.Mode ?? "incremental";
                if (job.Progress is CommentScanProgress progress)
                {
                    response.LoadedCount = progress.LoadedCount;
                    response.ExpectedCount = progress.ExpectedCount;
                }

                break;
        }

        switch (job.Result)
        {
            case CommentReplyResult reply:
                response.Commenter = reply.Commenter;
                response.CommentText = reply.CommentText;
                break;
            case CommentScanResult scan:
                response.LoadedCount = scan.Comments.Count;
                response.ExpectedCount = scan.ExpectedCount;
                response.Complete = scan.Complete;
                response.Comments = scan.Comments;
                response.StoryId = scan.StoryId;
                response.PageUrl = scan.PageUrl;
                response.Notes = scan.Notes;
                break;
        }

        return response;
    }

    public static CommentJobStatus StatusOf(JobState state) => state switch
    {
        JobState.Queued => CommentJobStatus.Queued,
        JobState.Running => CommentJobStatus.Running,
        JobState.Succeeded => CommentJobStatus.Done,
        _ => CommentJobStatus.Failed
    };
}
