using FbMessenger.Api.Models;
using FbMessenger.Automation;

namespace FbMessenger.Api.Services;

/// <summary>
/// The browser work of a send job, built from its (already checked and normalized) request: used when the request
/// comes in and again when a saved job is queued after a restart, so both run the same way.
/// </summary>
public sealed class SendJobFactory
{
    private readonly FacebookAutomation _automation;

    public SendJobFactory(FacebookAutomation automation)
    {
        _automation = automation;
    }

    public Func<Task<object?>> Message(SendMessageRequest request) => async () =>
    {
        if (!string.IsNullOrWhiteSpace(request.CommentId))
        {
            await _automation.SendPrivateReplyAsync(request.PageId, request.RecipientId, request.PostId!,
                request.CommentId!, request.Message, request.TimeoutSeconds);
        }
        else
        {
            await _automation.SendMessageAsync(request.PageId, request.RecipientId, request.Message, request.TimeoutSeconds);
        }

        return null;
    };

    public Func<Task<object?>> Reply(ReplyToCommentRequest request) => async () =>
        await _automation.ReplyToCommentAsync(
            request.PageId, request.PostId, request.CommentId, request.Message, request.TimeoutSeconds);
}
