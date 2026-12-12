using FbMessenger.Api.Services;

namespace FbMessenger.Api.Models;

public class MessageJobResponse
{
    public Guid JobId { get; set; }
    public MessageJobStatus Status { get; set; }
    public string? ErrorMessage { get; set; }
    public string PageId { get; set; } = string.Empty;
    public string RecipientId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }

    public static MessageJobResponse From(MessageJob job) => new()
    {
        JobId = job.Id,
        Status = job.Status,
        ErrorMessage = job.Error,
        PageId = job.Request.PageId,
        RecipientId = job.Request.RecipientId,
        CreatedAtUtc = job.CreatedAtUtc,
        CompletedAtUtc = job.CompletedAtUtc
    };
}
