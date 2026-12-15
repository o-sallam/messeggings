namespace FbMessenger.Api.Models;

public class SendMessageRequest
{
    public string PageId { get; set; } = string.Empty;
    public string RecipientId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    /// <summary>
    /// With commentId: the post of the comment, in any form POST /api/Comments/reply takes. Optional when commentId
    /// is in the {postId}_{commentId} form.
    /// </summary>
    public string? PostId { get; set; }

    /// <summary>
    /// The recipient's comment (numeric ID or {postId}_{commentId}). When set, the message goes as Facebook's private
    /// reply to that comment (the comment's "Send message"), which works for someone who never wrote to the page.
    /// Without it: /messages/t/{recipientId}, for people who already have a chat with the page.
    /// </summary>
    public string? CommentId { get; set; }

    public int TimeoutSeconds { get; set; } = 60;
}
