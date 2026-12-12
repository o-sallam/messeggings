namespace FbMessenger.Api.Models;

public class LoginRequest
{
    public string Email { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
}

public class CodeRequest
{
    public string Code { get; set; } = string.Empty;
}

public class ClickRequest
{
    /// <summary>Exact name of a button or link from the status' "buttons" list.</summary>
    public string Text { get; set; } = string.Empty;
}
