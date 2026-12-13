using FbMessenger.Api.Services;

namespace FbMessenger.Api.Models;

public enum MessageJobStatus { Queued, Sending, Sent, Failed }

public class MessageJobResponse
{
    public Guid JobId { get; set; }
    public MessageJobStatus Status { get; set; }
    public string? ErrorMessage { get; set; }
    public string PageId { get; set; } = string.Empty;
    public string RecipientId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public static MessageJobResponse From(AutomationJob job)
    {
        var request = (SendMessageRequest)job.Request;
        return new()
        {
            JobId = job.Id,
            Status = job.State switch
            {
                JobState.Queued => MessageJobStatus.Queued,
                JobState.Running => MessageJobStatus.Sending,
                JobState.Succeeded => MessageJobStatus.Sent,
                _ => MessageJobStatus.Failed
            },
            ErrorMessage = job.Error,
            PageId = request.PageId,
            RecipientId = request.RecipientId,
            CreatedAtUtc = job.CreatedAtUtc,
            CompletedAtUtc = job.CompletedAtUtc
        };
    }
}
