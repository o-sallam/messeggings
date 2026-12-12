namespace FbMessenger.Api.Models;

public class SendMessageRequest
{
    public string PageId { get; set; } = string.Empty;
    public string RecipientId { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public int TimeoutSeconds { get; set; } = 60;
}
